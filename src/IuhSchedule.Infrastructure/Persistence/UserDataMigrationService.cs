using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace IuhSchedule.Infrastructure.Persistence;

public sealed record UserDataMigrationResult(
    bool Migrated,
    string TargetDataRoot,
    string? SourceDataRoot,
    IReadOnlyList<string> Warnings);

/// <summary>
/// One-time, non-destructive intake of the old portable Data directory. It
/// only considers known app-owned locations, copies the database through a
/// consistent SQLite snapshot, and never deletes or moves the old source.
/// </summary>
public static class UserDataMigrationService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public static async Task<UserDataMigrationResult> MigrateLegacyIfNeededAsync(
        string targetDataRoot,
        string? executableDirectory = null,
        CancellationToken cancellationToken = default)
    {
        var target = AppStoragePaths.NormalizeDataDirectory(targetDataRoot);
        if (AppStoragePaths.LooksLikeInitializedDataRoot(target))
        {
            return new UserDataMigrationResult(false, target, null, []);
        }

        if (Directory.Exists(target)
            && Directory.EnumerateFileSystemEntries(target).Any())
        {
            throw new InvalidOperationException(
                $"UserData đích đã có file nhưng chưa có database hợp lệ: {target}. Không tự ghi đè; hãy chọn/khôi phục dữ liệu rõ ràng.");
        }

        var candidates = AppStoragePaths.GetKnownLegacyDataDirectories(executableDirectory)
            .Where(candidate => !string.Equals(candidate, target, StringComparison.OrdinalIgnoreCase))
            .Where(AppStoragePaths.LooksLikeInitializedDataRoot)
            .ToArray();
        if (candidates.Length == 0)
        {
            Directory.CreateDirectory(target);
            return new UserDataMigrationResult(false, target, null, []);
        }

        if (candidates.Length > 1)
        {
            throw new InvalidOperationException(
                "Tìm thấy nhiều kho Data cũ; không tự đoán. Hãy chọn một thư mục cũ trước khi chạy lại:\n"
                + string.Join(Environment.NewLine, candidates));
        }

        var source = candidates[0];
        var staging = target + $".migration-{Guid.NewGuid():N}";
        Directory.CreateDirectory(staging);
        try
        {
            await SnapshotDatabaseAsync(
                Path.Combine(source, "iuh-schedule.db"),
                Path.Combine(staging, "iuh-schedule.db"),
                cancellationToken).ConfigureAwait(false);

            foreach (var directoryName in new[] { "ThemeAssets", "ImportedThemes", "ImportedFiles" })
            {
                var sourceDirectory = Path.Combine(source, directoryName);
                if (Directory.Exists(sourceDirectory))
                {
                    CopyDirectory(sourceDirectory, Path.Combine(staging, directoryName));
                }
            }

            foreach (var file in Directory.EnumerateFiles(source))
            {
                var name = Path.GetFileName(file);
                if (name.Equals("iuh-schedule.db", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("iuh-schedule.db-wal", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("iuh-schedule.db-shm", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("userdata.lock", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                {
                    throw new IOException($"Không sao chép reparse point trong kho cũ: {file}");
                }

                File.Copy(file, Path.Combine(staging, name), overwrite: false);
            }

            NormalizeMigratedManifest(staging, target);

            File.WriteAllText(
                Path.Combine(staging, "userdata-migration.txt"),
                $"Nguồn dữ liệu cũ: {source}{Environment.NewLine}Thời điểm tiếp nhận: {DateTimeOffset.UtcNow:O}{Environment.NewLine}");

            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: false);
            }
            Directory.Move(staging, target);
            return new UserDataMigrationResult(
                true,
                target,
                source,
                ["Đã sao chép dữ liệu cũ; thư mục Data nguồn được giữ nguyên."]);
        }
        catch
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            throw;
        }
    }

    private static async Task SnapshotDatabaseAsync(string source, string destination, CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = source,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout = 5000; VACUUM INTO $destination;";
        command.Parameters.AddWithValue("$destination", destination);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void NormalizeMigratedManifest(string staging, string target)
    {
        var path = Path.Combine(staging, "userdata-manifest.json");
        if (!File.Exists(path)) return;

        UserDataManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<UserDataManifest>(File.ReadAllText(path));
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Manifest UserData cũ bị hỏng; nguồn dữ liệu được giữ nguyên.", exception);
        }

        if (manifest is null)
        {
            throw new InvalidDataException("Manifest UserData cũ không hợp lệ; nguồn dữ liệu được giữ nguyên.");
        }

        if (manifest.SchemaVersion == 0
            && string.IsNullOrWhiteSpace(manifest.DataRootId)
            && manifest.Resources is null)
        {
            manifest = new UserDataManifest(UserDataManifest.CurrentSchemaVersion, AppStoragePaths.GetDataRootIdentity(target), []);
        }
        else if (manifest.SchemaVersion is < 1 or > UserDataManifest.CurrentSchemaVersion)
        {
            throw new InvalidDataException("Manifest UserData cũ dùng schema không tương thích; nguồn dữ liệu được giữ nguyên.");
        }
        else
        {
            manifest = manifest with
            {
                DataRootId = AppStoragePaths.GetDataRootIdentity(target),
                Resources = manifest.Resources ?? []
            };
        }

        File.WriteAllText(path, JsonSerializer.Serialize(manifest, JsonOptions));
    }

    private static void CopyDirectory(string source, string destination)
    {
        if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Không sao chép reparse point trong kho cũ: {source}");
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            if (new DirectoryInfo(directory).Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Không sao chép reparse point trong kho cũ: {directory}");
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }

        foreach (var file in Directory.EnumerateFiles(source))
        {
            if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Không sao chép reparse point trong kho cũ: {file}");
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: false);
        }
    }
}
