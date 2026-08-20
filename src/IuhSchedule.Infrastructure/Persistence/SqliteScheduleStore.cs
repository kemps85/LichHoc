using System.Globalization;
using System.Text.Json;
using IuhSchedule.Core.Changes;
using IuhSchedule.Core.Importing;
using IuhSchedule.Core.Models;
using IuhSchedule.Core.Persistence;
using IuhSchedule.Core.Themes;
using Microsoft.Data.Sqlite;

namespace IuhSchedule.Infrastructure.Persistence;

public sealed class SqliteScheduleStore(string databasePath) : IScheduleStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General);
    private readonly string _databasePath = Path.GetFullPath(databasePath);

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA foreign_keys = ON;
            CREATE TABLE IF NOT EXISTS import_versions (
                id TEXT PRIMARY KEY,
                document_hash TEXT NOT NULL,
                file_name TEXT NOT NULL,
                parser_id TEXT NOT NULL,
                imported_at TEXT NOT NULL,
                event_count INTEGER NOT NULL,
                is_active INTEGER NOT NULL DEFAULT 0,
                requires_review INTEGER NOT NULL DEFAULT 0,
                issues_json TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_import_versions_active ON import_versions(is_active, imported_at DESC);
            CREATE TABLE IF NOT EXISTS pdf_events (
                import_version_id TEXT NOT NULL,
                event_id TEXT NOT NULL,
                event_json TEXT NOT NULL,
                PRIMARY KEY(import_version_id, event_id),
                FOREIGN KEY(import_version_id) REFERENCES import_versions(id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS user_events (
                event_id TEXT PRIMARY KEY,
                event_json TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS app_settings (
                setting_key TEXT PRIMARY KEY,
                setting_value TEXT NOT NULL
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ScheduleEvent>> GetEventsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var pdfEvents = await ReadActivePdfEventsAsync(connection, cancellationToken).ConfigureAwait(false);
        var userEvents = await ReadUserEventsAsync(connection, cancellationToken).ConfigureAwait(false);
        var overriddenKeys = userEvents.Where(item => !string.IsNullOrWhiteSpace(item.OverridesMatchKey))
            .Select(item => item.OverridesMatchKey)
            .ToHashSet(StringComparer.Ordinal);
        return pdfEvents.Where(item => !overriddenKeys.Contains(item.MatchKey))
            .Concat(userEvents)
            .Where(item => !item.IsDeleted)
            .OrderBy(item => item.Start)
            .ThenBy(item => item.CourseName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public async Task<ImportPreview> PreviewImportAsync(ImportResult import, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(import);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var current = await ReadActivePdfEventsAsync(connection, cancellationToken).ConfigureAwait(false);
        var activeHash = await ReadActiveHashAsync(connection, cancellationToken).ConfigureAwait(false);
        return new ImportPreview(
            import,
            ScheduleDiffService.Compare(current, import.Events),
            string.Equals(activeHash, import.DocumentHash, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<Guid> ApplyImportAsync(
        ImportResult import,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(import);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        var id = Guid.NewGuid();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var deactivate = connection.CreateCommand();
        deactivate.Transaction = (SqliteTransaction)transaction;
        deactivate.CommandText = "UPDATE import_versions SET is_active = 0 WHERE is_active = 1;";
        await deactivate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        var insertVersion = connection.CreateCommand();
        insertVersion.Transaction = (SqliteTransaction)transaction;
        insertVersion.CommandText = """
            INSERT INTO import_versions
                (id, document_hash, file_name, parser_id, imported_at, event_count, is_active, requires_review, issues_json)
            VALUES
                ($id, $hash, $file, $parser, $time, $count, 1, $review, $issues);
            """;
        insertVersion.Parameters.AddWithValue("$id", id.ToString("D"));
        insertVersion.Parameters.AddWithValue("$hash", import.DocumentHash);
        insertVersion.Parameters.AddWithValue("$file", Path.GetFileName(fileName));
        insertVersion.Parameters.AddWithValue("$parser", import.ParserId);
        insertVersion.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        insertVersion.Parameters.AddWithValue("$count", import.Events.Count);
        insertVersion.Parameters.AddWithValue("$review", import.RequiresReview ? 1 : 0);
        insertVersion.Parameters.AddWithValue("$issues", JsonSerializer.Serialize(import.Issues, JsonOptions));
        await insertVersion.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        foreach (var scheduleEvent in import.Events)
        {
            var insertEvent = connection.CreateCommand();
            insertEvent.Transaction = (SqliteTransaction)transaction;
            insertEvent.CommandText = """
                INSERT INTO pdf_events(import_version_id, event_id, event_json)
                VALUES($version, $event, $json);
                """;
            insertEvent.Parameters.AddWithValue("$version", id.ToString("D"));
            insertEvent.Parameters.AddWithValue("$event", scheduleEvent.Id.ToString("D"));
            insertEvent.Parameters.AddWithValue("$json", JsonSerializer.Serialize(scheduleEvent, JsonOptions));
            await insertEvent.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return id;
    }

    public async Task<bool> UndoLastImportAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var query = connection.CreateCommand();
        query.CommandText = """
            SELECT id
            FROM import_versions
            WHERE imported_at < (SELECT imported_at FROM import_versions WHERE is_active = 1 LIMIT 1)
            ORDER BY imported_at DESC
            LIMIT 1;
            """;
        var previousId = await query.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(previousId))
        {
            return false;
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var deactivate = connection.CreateCommand();
        deactivate.Transaction = (SqliteTransaction)transaction;
        deactivate.CommandText = "UPDATE import_versions SET is_active = 0 WHERE is_active = 1;";
        await deactivate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        var activate = connection.CreateCommand();
        activate.Transaction = (SqliteTransaction)transaction;
        activate.CommandText = "UPDATE import_versions SET is_active = 1 WHERE id = $id;";
        activate.Parameters.AddWithValue("$id", previousId);
        await activate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<IReadOnlyList<ImportVersionSummary>> GetImportHistoryAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, document_hash, file_name, parser_id, imported_at, event_count, is_active, requires_review
            FROM import_versions ORDER BY imported_at DESC;
            """;
        var result = new List<ImportVersionSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new ImportVersionSummary(
                Guid.Parse(reader.GetString(0)),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture),
                reader.GetInt32(5),
                reader.GetInt32(6) == 1,
                reader.GetInt32(7) == 1));
        }

        return result;
    }

    public async Task SaveUserEventAsync(ScheduleEvent scheduleEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scheduleEvent);
        scheduleEvent.Validate();
        var value = scheduleEvent.SourceKind == ScheduleSourceKind.Pdf
            ? scheduleEvent with { SourceKind = ScheduleSourceKind.UserOverride, IsUserModified = true }
            : scheduleEvent;
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO user_events(event_id, event_json, updated_at)
            VALUES($id, $json, $time)
            ON CONFLICT(event_id) DO UPDATE SET event_json = excluded.event_json, updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$id", value.Id.ToString("D"));
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(value, JsonOptions));
        command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteEventAsync(ScheduleEvent scheduleEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scheduleEvent);
        if (scheduleEvent.SourceKind == ScheduleSourceKind.Manual)
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM user_events WHERE event_id = $id;";
            command.Parameters.AddWithValue("$id", scheduleEvent.Id.ToString("D"));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (scheduleEvent.SourceKind == ScheduleSourceKind.UserOverride
            && !string.IsNullOrWhiteSpace(scheduleEvent.OverridesMatchKey))
        {
            await SaveUserEventAsync(scheduleEvent with { IsDeleted = true }, cancellationToken).ConfigureAwait(false);
            return;
        }

        var tombstone = scheduleEvent with
        {
            Id = Guid.NewGuid(),
            SourceKind = ScheduleSourceKind.UserOverride,
            IsUserModified = true,
            IsDeleted = true,
            OverridesMatchKey = scheduleEvent.MatchKey
        };
        await SaveUserEventAsync(tombstone, cancellationToken).ConfigureAwait(false);
    }

    public async Task<UiThemeDefinition> GetThemeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT setting_value FROM app_settings WHERE setting_key = 'active_theme';";
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return string.IsNullOrWhiteSpace(value)
            ? UiThemeDefinition.Default
            : UiThemeDefinition.FromJson(value);
    }

    public async Task SaveThemeAsync(UiThemeDefinition theme, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(theme);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO app_settings(setting_key, setting_value)
            VALUES('active_theme', $value)
            ON CONFLICT(setting_key) DO UPDATE SET setting_value = excluded.setting_value;
            """;
        command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(theme.Normalize(), JsonOptions));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        }.ToString();
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static async Task<ScheduleEvent[]> ReadActivePdfEventsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT e.event_json
            FROM pdf_events e
            JOIN import_versions v ON v.id = e.import_version_id
            WHERE v.is_active = 1;
            """;
        return await ReadEventsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ScheduleEvent[]> ReadUserEventsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT event_json FROM user_events;";
        return await ReadEventsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ScheduleEvent[]> ReadEventsAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var result = new List<ScheduleEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var scheduleEvent = JsonSerializer.Deserialize<ScheduleEvent>(reader.GetString(0), JsonOptions);
            if (scheduleEvent is not null)
            {
                result.Add(scheduleEvent);
            }
        }

        return result.ToArray();
    }

    private static async Task<string?> ReadActiveHashAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT document_hash FROM import_versions WHERE is_active = 1 LIMIT 1;";
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }
}
