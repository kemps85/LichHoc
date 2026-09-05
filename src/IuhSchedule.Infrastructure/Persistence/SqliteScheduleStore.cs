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
    private const int CurrentSchemaVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General);
    private readonly string _databasePath = Path.GetFullPath(databasePath);

    public bool ThemeNeedsRecovery { get; private set; }
    public string? ThemeRecoveryPayload { get; private set; }
    public IReadOnlyList<ScheduleLoadIssue> LastLoadIssues { get; private set; } = [];

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
        await PreflightExistingDatabaseAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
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
            CREATE UNIQUE INDEX IF NOT EXISTS ux_import_versions_single_active
                ON import_versions(is_active) WHERE is_active = 1;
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
            CREATE TABLE IF NOT EXISTS app_metadata (
                metadata_key TEXT PRIMARY KEY,
                metadata_value TEXT NOT NULL
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        var version = await ReadMetadataAsync(connection, "schema_version", cancellationToken).ConfigureAwait(false);
        if (version is not null
            && (!long.TryParse(version, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                || parsed < 1
                || parsed > CurrentSchemaVersion))
        {
            throw new InvalidDataException("UserData dùng schema tương lai hoặc schema không hợp lệ; dữ liệu gốc được giữ nguyên.");
        }

        if (version is null)
        {
            await WriteMetadataAsync(connection, "schema_version", CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        }

        if (await ReadMetadataAsync(connection, "schedule_revision", cancellationToken).ConfigureAwait(false) is null)
        {
            await WriteMetadataAsync(connection, "schedule_revision", "0", cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<ScheduleEvent>> GetEventsAsync(CancellationToken cancellationToken = default)
    {
        LastLoadIssues = [];
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var pdfEvents = await ReadActivePdfEventsAsync(connection, cancellationToken).ConfigureAwait(false);
        var userEvents = await ReadUserEventsAsync(connection, cancellationToken).ConfigureAwait(false);
        if (LastLoadIssues.Count > 0)
        {
            throw new InvalidDataException(
                $"UserData có {LastLoadIssues.Count} dòng lịch bị lỗi ({string.Join(", ", LastLoadIssues.Select(issue => issue.Table).Distinct(StringComparer.Ordinal))}); dữ liệu gốc được giữ nguyên và không thể hiển thị lịch hiệu lực an toàn.");
        }
        var newOverrideKeys = userEvents
            .Where(item => item.HasNewOverrideIdentity)
            .Select(item => item.OverridesReconciliationKey)
            .ToHashSet(StringComparer.Ordinal);
        var legacyOverrideKeys = userEvents
            .Where(item => !item.HasNewOverrideIdentity)
            .Select(item => item.OverridesMatchKey)
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .ToHashSet(StringComparer.Ordinal);
        return pdfEvents.Where(item => !newOverrideKeys.Contains(item.ReconciliationKey) && !legacyOverrideKeys.Contains(item.MatchKey))
            .Concat(userEvents)
            .Where(item => !item.IsDeleted)
            .OrderBy(item => item.Start)
            .ThenBy(item => item.CourseName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public async Task<long> GetScheduleRevisionAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadRevisionAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ImportPreview> PreviewImportAsync(ImportResult import, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(import);
        LastLoadIssues = [];
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var current = await ReadActivePdfEventsAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
        var userEvents = await ReadUserEventsAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
        if (LastLoadIssues.Count > 0)
        {
            throw new InvalidDataException(
                $"UserData có {LastLoadIssues.Count} dòng lịch bị lỗi; không thể tạo preview an toàn. Dữ liệu gốc được giữ nguyên.");
        }
        var active = await ReadActiveVersionAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
        var revision = await ReadRevisionAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new ImportPreview(
            import,
            ScheduleDiffService.Compare(current, import.Events),
            string.Equals(active.DocumentHash, import.DocumentHash, StringComparison.OrdinalIgnoreCase))
        {
            ActiveDocumentHash = active.DocumentHash,
            ActiveVersionId = active.Id,
            BaseRevision = revision,
            ImportEventFingerprint = import.EventFingerprint,
            EffectiveChanges = ScheduleDiffService.Compare(
                MergeEffectiveEvents(current, userEvents),
                MergeEffectiveEvents(import.Events, userEvents))
        };
    }

    public async Task<Guid> ApplyImportAsync(
        ImportResult import,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        var preview = await PreviewImportAsync(import, cancellationToken).ConfigureAwait(false);
        return await ApplyImportAsync(import, fileName, preview, warningsAcknowledged: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Guid> ApplyImportAsync(
        ImportResult import,
        string fileName,
        string? expectedActiveDocumentHash,
        CancellationToken cancellationToken = default)
    {
        var preview = await PreviewImportAsync(import, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(preview.ActiveDocumentHash, expectedActiveDocumentHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Lịch đã thay đổi sau khi mở phần xem trước; hãy tạo lại preview trước khi áp dụng.");
        }

        return await ApplyImportAsync(import, fileName, preview, warningsAcknowledged: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Guid> ApplyImportAsync(
        ImportResult import,
        string fileName,
        string? expectedActiveDocumentHash,
        bool warningsAcknowledged,
        CancellationToken cancellationToken = default)
    {
        var preview = await PreviewImportAsync(import, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(preview.ActiveDocumentHash, expectedActiveDocumentHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Lịch đã thay đổi sau khi mở phần xem trước; hãy tạo lại preview trước khi áp dụng.");
        }

        return await ApplyImportAsync(import, fileName, preview, warningsAcknowledged, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Guid> ApplyImportAsync(
        ImportResult import,
        string fileName,
        ImportPreview preview,
        bool warningsAcknowledged,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (!string.Equals(preview.Import.DocumentHash, import.DocumentHash, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(preview.Import.ParserId, import.ParserId, StringComparison.Ordinal)
            || preview.Import.Events.Count != import.Events.Count
            || !string.Equals(preview.ImportEventFingerprint, import.EventFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Phần xem trước không còn khớp với kết quả PDF hiện tại; hãy tạo lại preview.");
        }

        return await ApplyImportCoreAsync(
            import,
            fileName,
            preview.ActiveDocumentHash,
            preview.BaseRevision,
            warningsAcknowledged,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<Guid> ApplyImportCoreAsync(
        ImportResult import,
        string fileName,
        string? expectedActiveDocumentHash,
        long? expectedRevision,
        bool warningsAcknowledged,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(import);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ValidateImportForApply(import, warningsAcknowledged);
        var id = Guid.NewGuid();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var currentRevision = await ReadRevisionAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
        if (expectedRevision is not null && currentRevision != expectedRevision.Value)
        {
            throw new InvalidOperationException("Lịch đã thay đổi sau khi mở phần xem trước (revision khác). Hãy tạo lại phần xem trước trước khi áp dụng.");
        }

        var activeHash = await ReadActiveHashAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
        if ((expectedRevision is not null || expectedActiveDocumentHash is not null)
            && !string.Equals(activeHash, expectedActiveDocumentHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Lịch đã thay đổi sau khi mở phần xem trước. Hãy tạo lại phần xem trước trước khi áp dụng.");
        }

        if (string.Equals(activeHash, import.DocumentHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Đây là đúng file PDF đang được áp dụng; không có phiên bản mới để lưu.");
        }

        var currentEvents = await ReadActivePdfEventsAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
        if (ScheduleDiffService.Compare(currentEvents, import.Events).Any(change => change.Kind == ScheduleChangeKind.Conflict))
        {
            throw new InvalidOperationException("PDF có các buổi trùng cùng môn, ngày và giờ; hãy xử lý xung đột trước khi áp dụng.");
        }

        using var deactivate = connection.CreateCommand();
        deactivate.Transaction = (SqliteTransaction)transaction;
        deactivate.CommandText = "UPDATE import_versions SET is_active = 0 WHERE is_active = 1;";
        await deactivate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        using var insertVersion = connection.CreateCommand();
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
            using var insertEvent = connection.CreateCommand();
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

        await WriteRevisionAsync(connection, (SqliteTransaction)transaction, currentRevision + 1, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return id;
    }

    private static void ValidateImportForApply(ImportResult import, bool warningsAcknowledged)
    {
        if (!import.CanBeApplied)
        {
            var error = import.Issues.FirstOrDefault(issue => issue.Severity == ImportIssueSeverity.Error);
            throw new InvalidOperationException(error?.Message ?? "PDF không có buổi học hợp lệ để áp dụng.");
        }

        if (import.HasWarnings && !warningsAcknowledged)
        {
            throw new InvalidOperationException("PDF có cảnh báo hoặc buổi độ tin cậy thấp; cần người dùng xác nhận trong phần xem trước trước khi áp dụng.");
        }

        foreach (var scheduleEvent in import.Events)
        {
            scheduleEvent.Validate();
        }
    }

    public async Task<bool> UndoLastImportAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        using var query = connection.CreateCommand();
        query.Transaction = (SqliteTransaction)transaction;
        query.CommandText = """
            SELECT previous.id
            FROM import_versions AS previous
            JOIN import_versions AS active ON active.is_active = 1
            WHERE previous.is_active = 0
              AND (previous.imported_at < active.imported_at
                   OR (previous.imported_at = active.imported_at AND previous.id < active.id))
            ORDER BY previous.imported_at DESC, previous.id DESC
            LIMIT 1;
            """;
        var previousId = await query.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(previousId))
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        using var deactivate = connection.CreateCommand();
        deactivate.Transaction = (SqliteTransaction)transaction;
        deactivate.CommandText = "UPDATE import_versions SET is_active = 0 WHERE is_active = 1;";
        await deactivate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        using var activate = connection.CreateCommand();
        activate.Transaction = (SqliteTransaction)transaction;
        activate.CommandText = "UPDATE import_versions SET is_active = 1 WHERE id = $id;";
        activate.Parameters.AddWithValue("$id", previousId);
        await activate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        var revision = await ReadRevisionAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
        await WriteRevisionAsync(connection, (SqliteTransaction)transaction, revision + 1, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<IReadOnlyList<ImportVersionSummary>> GetImportHistoryAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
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

    public async Task SaveUserEventAsync(ScheduleEvent scheduleEvent, CancellationToken cancellationToken = default) =>
        await SaveUserEventsAsync([scheduleEvent], cancellationToken).ConfigureAwait(false);

    public async Task SaveUserEventsAsync(
        IReadOnlyList<ScheduleEvent> scheduleEvents,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scheduleEvents);
        if (scheduleEvents.Count == 0)
        {
            return;
        }

        var values = scheduleEvents.Select(PrepareUserEvent).ToArray();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var value in values)
        {
            using var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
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

        var revision = await ReadRevisionAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
        await WriteRevisionAsync(connection, (SqliteTransaction)transaction, revision + 1, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static ScheduleEvent PrepareUserEvent(ScheduleEvent scheduleEvent)
    {
        ArgumentNullException.ThrowIfNull(scheduleEvent);
        scheduleEvent.Validate();
        if (scheduleEvent.SourceKind != ScheduleSourceKind.Pdf)
        {
            return scheduleEvent;
        }

        return scheduleEvent with
        {
            SourceKind = ScheduleSourceKind.UserOverride,
            IsUserModified = true,
            OverridesMatchKey = string.IsNullOrWhiteSpace(scheduleEvent.OverridesMatchKey)
                ? scheduleEvent.MatchKey
                : scheduleEvent.OverridesMatchKey,
            OverridesReconciliationKey = string.IsNullOrWhiteSpace(scheduleEvent.OverridesReconciliationKey)
                ? scheduleEvent.ReconciliationKey
                : scheduleEvent.OverridesReconciliationKey
        };
    }

    public async Task DeleteEventAsync(ScheduleEvent scheduleEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scheduleEvent);
        if (scheduleEvent.SourceKind == ScheduleSourceKind.Manual)
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = "DELETE FROM user_events WHERE event_id = $id;";
            command.Parameters.AddWithValue("$id", scheduleEvent.Id.ToString("D"));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            var revision = await ReadRevisionAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
            await WriteRevisionAsync(connection, (SqliteTransaction)transaction, revision + 1, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (scheduleEvent.SourceKind == ScheduleSourceKind.UserOverride
            && scheduleEvent.OverrideIdentityKeys.Count > 0)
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
            OverridesMatchKey = scheduleEvent.MatchKey,
            OverridesReconciliationKey = scheduleEvent.ReconciliationKey
        };
        await SaveUserEventAsync(tombstone, cancellationToken).ConfigureAwait(false);
    }

    public async Task<UiThemeDefinition> GetThemeAsync(CancellationToken cancellationToken = default)
    {
        ThemeNeedsRecovery = false;
        ThemeRecoveryPayload = null;
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT setting_value FROM app_settings WHERE setting_key = 'active_theme';";
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(value))
        {
            return UiThemeDefinition.Default;
        }

        try
        {
            return UiThemeDefinition.FromJson(value);
        }
        catch (JsonException)
        {
            ThemeNeedsRecovery = true;
            ThemeRecoveryPayload = value;
            return UiThemeDefinition.Default;
        }
        catch (InvalidDataException)
        {
            ThemeNeedsRecovery = true;
            ThemeRecoveryPayload = value;
            return UiThemeDefinition.Default;
        }
        catch (InvalidOperationException)
        {
            ThemeNeedsRecovery = true;
            ThemeRecoveryPayload = value;
            return UiThemeDefinition.Default;
        }
    }

    public async Task SaveThemeAsync(UiThemeDefinition theme, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(theme);
        theme.Validate();
        var normalized = theme.Normalize();
        normalized.Validate();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO app_settings(setting_key, setting_value)
            VALUES('active_theme', $value)
            ON CONFLICT(setting_key) DO UPDATE SET setting_value = excluded.setting_value;
            """;
        command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(normalized, JsonOptions));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        ThemeNeedsRecovery = false;
        ThemeRecoveryPayload = null;
    }

    public async Task<ReminderSettings> GetReminderSettingsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT setting_value FROM app_settings WHERE setting_key = 'reminder_settings';";
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(value))
        {
            return new ReminderSettings();
        }

        try
        {
            var settings = JsonSerializer.Deserialize<ReminderSettings>(value, JsonOptions);
            return settings is null
                ? new ReminderSettings()
                : settings with { HorizonDays = Math.Clamp(settings.HorizonDays, 1, 3650) };
        }
        catch (JsonException)
        {
            return new ReminderSettings();
        }
    }

    public async Task SaveReminderSettingsAsync(ReminderSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var normalized = settings with { HorizonDays = Math.Clamp(settings.HorizonDays, 1, 3650) };
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO app_settings(setting_key, setting_value)
            VALUES('reminder_settings', $value)
            ON CONFLICT(setting_key) DO UPDATE SET setting_value = excluded.setting_value;
            """;
        command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(normalized, JsonOptions));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed record ActiveVersionInfo(Guid? Id, string? DocumentHash);

    private static ScheduleEvent[] MergeEffectiveEvents(
        IReadOnlyList<ScheduleEvent> pdfEvents,
        IReadOnlyList<ScheduleEvent> userEvents)
    {
        var newKeys = userEvents.Where(item => item.HasNewOverrideIdentity)
            .Select(item => item.OverridesReconciliationKey)
            .ToHashSet(StringComparer.Ordinal);
        var legacyKeys = userEvents.Where(item => !item.HasNewOverrideIdentity)
            .Select(item => item.OverridesMatchKey)
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .ToHashSet(StringComparer.Ordinal);
        return pdfEvents
            .Where(item => !newKeys.Contains(item.ReconciliationKey) && !legacyKeys.Contains(item.MatchKey))
            .Concat(userEvents)
            .Where(item => !item.IsDeleted)
            .ToArray();
    }

    private static async Task<ActiveVersionInfo> ReadActiveVersionAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id, document_hash FROM import_versions WHERE is_active = 1 LIMIT 1;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new ActiveVersionInfo(null, null);
        }

        return new ActiveVersionInfo(Guid.Parse(reader.GetString(0)), reader.GetString(1));
    }

    private static async Task<long> ReadRevisionAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var value = await ReadMetadataAsync(connection, "schedule_revision", cancellationToken, transaction).ConfigureAwait(false);
        if (value is null) return 0;
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var revision) && revision >= 0
            ? revision
            : throw new InvalidDataException("schedule_revision trong UserData không hợp lệ.");
    }

    private static async Task<string?> ReadMetadataAsync(
        SqliteConnection connection,
        string key,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        if (transaction is not null) command.Transaction = transaction;
        command.CommandText = "SELECT metadata_value FROM app_metadata WHERE metadata_key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    private static async Task WriteMetadataAsync(
        SqliteConnection connection,
        string key,
        string value,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        if (transaction is not null) command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO app_metadata(metadata_key, metadata_value)
            VALUES($key, $value)
            ON CONFLICT(metadata_key) DO UPDATE SET metadata_value = excluded.metadata_value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Task WriteRevisionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long revision,
        CancellationToken cancellationToken) =>
        WriteMetadataAsync(connection, "schedule_revision", revision.ToString(CultureInfo.InvariantCulture), cancellationToken, transaction);

    private static Task WriteRevisionAsync(
        SqliteConnection connection,
        long revision,
        CancellationToken cancellationToken) =>
        WriteMetadataAsync(connection, "schedule_revision", revision.ToString(CultureInfo.InvariantCulture), cancellationToken);

    private async Task PreflightExistingDatabaseAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_databasePath))
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken, readOnly: true).ConfigureAwait(false);
        if (await TableExistsAsync(connection, "app_metadata", cancellationToken).ConfigureAwait(false))
        {
            ValidateSchemaVersion(await ReadMetadataAsync(connection, "schema_version", cancellationToken).ConfigureAwait(false));
        }

        if (await TableExistsAsync(connection, "import_versions", cancellationToken).ConfigureAwait(false))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM import_versions WHERE is_active = 1;";
            var activeCount = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            if (activeCount > 1)
            {
                throw new InvalidDataException("UserData có nhiều phiên bản lịch PDF đang hoạt động; dữ liệu gốc được giữ nguyên.");
            }
        }
    }

    private static void ValidateSchemaVersion(string? version)
    {
        if (version is not null
            && (!long.TryParse(version, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                || parsed < 1
                || parsed > CurrentSchemaVersion))
        {
            throw new InvalidDataException("UserData dùng schema tương lai hoặc schema không hợp lệ; dữ liệu gốc được giữ nguyên.");
        }
    }

    private static async Task<bool> TableExistsAsync(
        SqliteConnection connection,
        string table,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
        command.Parameters.AddWithValue("$name", table);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken, bool readOnly = false)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        }.ToString();
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        using var pragmas = connection.CreateCommand();
        pragmas.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        await pragmas.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private async Task<ScheduleEvent[]> ReadActivePdfEventsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT e.event_json, e.event_id
            FROM pdf_events e
            JOIN import_versions v ON v.id = e.import_version_id
            WHERE v.is_active = 1;
            """;
        return await ReadEventsAsync(command, "pdf_events", cancellationToken).ConfigureAwait(false);
    }

    private async Task<ScheduleEvent[]> ReadActivePdfEventsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT e.event_json, e.event_id
            FROM pdf_events e
            JOIN import_versions v ON v.id = e.import_version_id
            WHERE v.is_active = 1;
            """;
        return await ReadEventsAsync(command, "pdf_events", cancellationToken).ConfigureAwait(false);
    }

    private async Task<ScheduleEvent[]> ReadUserEventsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
        => await ReadUserEventsAsync(connection, transaction: null, cancellationToken).ConfigureAwait(false);

    private async Task<ScheduleEvent[]> ReadUserEventsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        if (transaction is not null) command.Transaction = transaction;
        command.CommandText = "SELECT event_json, event_id FROM user_events;";
        return await ReadEventsAsync(command, "user_events", cancellationToken).ConfigureAwait(false);
    }

    private async Task<ScheduleEvent[]> ReadEventsAsync(
        SqliteCommand command,
        string table,
        CancellationToken cancellationToken)
    {
        var result = new List<ScheduleEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                var scheduleEvent = JsonSerializer.Deserialize<ScheduleEvent>(reader.GetString(0), JsonOptions);
                if (scheduleEvent is not null)
                {
                    scheduleEvent.Validate();
                    result.Add(scheduleEvent);
                }
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException or ArgumentException or InvalidCastException)
            {
                var rowId = reader.FieldCount > 1 && !reader.IsDBNull(1) ? reader.GetString(1) : null;
                LastLoadIssues = LastLoadIssues
                    .Append(new ScheduleLoadIssue(table, rowId, exception.Message))
                    .ToArray();
            }
        }

        return result.ToArray();
    }

    private static async Task<string?> ReadActiveHashAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT document_hash FROM import_versions WHERE is_active = 1 LIMIT 1;";
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    private static async Task<string?> ReadActiveHashAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT document_hash FROM import_versions WHERE is_active = 1 LIMIT 1;";
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }
}
