using System.IO.Compression;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace IuhSchedule.Infrastructure.Persistence;

public sealed record UserDataBackupEntry(string RelativePath, long Length, string Sha256);

public sealed record UserDataBackupManifest(
    int FormatVersion,
    string CreatedForDataRoot,
    DateTimeOffset CreatedAt,
    IReadOnlyList<UserDataBackupEntry> Entries)
{
    public const int CurrentFormatVersion = 1;
}

public sealed record UserDataRestorePreview(
    string BackupPath,
    string SourceDataRoot,
    IReadOnlyList<UserDataBackupEntry> Entries,
    long TotalBytes)
{
    public string ArchiveSha256 { get; init; } = string.Empty;
    public string? TargetDataRoot { get; init; }
}

public sealed record UserDataRestoreResult(
    string BackupPath,
    string TargetDataRoot,
    string SafetyBackupPath,
    int RestoredFileCount);

/// <summary>
/// Creates and restores a complete UserData archive. SQLite is snapshotted
/// with VACUUM INTO, so a live WAL database is never copied by simply taking
/// the three database files. Restore validates every entry before it changes
/// the target and always keeps a safety backup of the current target.
/// </summary>
public sealed class UserDataBackupService
{
    private const string BackupManifestName = "backup-manifest.json";
    private const string OperationLockName = "userdata-operation.lock";
    private const string ToolDirectoryName = "Tools";
    private const long MaximumArchiveBytes = 1024L * 1024L * 1024L;
    private const long MaximumEntryBytes = 512L * 1024L * 1024L;
    private const long MaximumManifestBytes = 1024L * 1024L;
    private const long MaximumUncompressedBytes = 2L * 1024L * 1024L * 1024L;
    private const int MaximumEntryCount = 10_000;
    private readonly string _dataRoot;

    public UserDataBackupService(string dataRoot)
    {
        _dataRoot = AppStoragePaths.NormalizeDataDirectory(dataRoot);
    }

    public string DataRoot => _dataRoot;

    public async Task<string> CreateBackupAsync(
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        var destination = Path.GetFullPath(destinationPath);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        EnsureBackupDestinationIsSafe(destination);
        using var operationLock = AcquireOperationLock();
        return await CreateBackupCoreAsync(destination, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> CreateBackupCoreAsync(string destination, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), $"iuh-schedule-backup-{Guid.NewGuid():N}");
        var temporaryArchive = destination + $".{Guid.NewGuid():N}.staged";
        Directory.CreateDirectory(temporaryDirectory);
        string? databaseSnapshot = null;
        try
        {
            databaseSnapshot = await CreateDatabaseSnapshotAsync(temporaryDirectory, cancellationToken).ConfigureAwait(false);
            var entries = EnumerateBackupEntries(databaseSnapshot);
            await using (var stream = new FileStream(temporaryArchive, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var source in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = archive.CreateEntry(source.RelativePath, CompressionLevel.Optimal);
                    await using var input = new FileStream(source.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                    await using var output = entry.Open();
                    await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                }

                var manifest = new UserDataBackupManifest(
                    UserDataBackupManifest.CurrentFormatVersion,
                    AppStoragePaths.GetDataRootIdentity(_dataRoot),
                    DateTimeOffset.UtcNow,
                    entries.Select(item => item.Entry).ToArray());
                var manifestEntry = archive.CreateEntry(BackupManifestName, CompressionLevel.Optimal);
                await using var manifestStream = manifestEntry.Open();
                await JsonSerializer.SerializeAsync(manifestStream, manifest, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            // Re-read the staged archive before activation. This catches a
            // file changing while it was being copied and prevents returning
            // a backup whose manifest hashes do not describe its payload.
            await ValidateBackupAsync(temporaryArchive, cancellationToken).ConfigureAwait(false);
            File.Move(temporaryArchive, destination, overwrite: true);
            return destination;
        }
        finally
        {
            if (File.Exists(temporaryArchive)) File.Delete(temporaryArchive);
            if (databaseSnapshot is not null && File.Exists(databaseSnapshot)) File.Delete(databaseSnapshot);
            if (Directory.Exists(temporaryDirectory)) Directory.Delete(temporaryDirectory, recursive: true);
        }
    }

    public static async Task<UserDataRestorePreview> ValidateBackupAsync(
        string backupPath,
        CancellationToken cancellationToken = default)
    {
        var archive = await ReadAndValidateArchiveAsync(backupPath, cancellationToken).ConfigureAwait(false);
        try
        {
            var archiveHash = await HashFileAsync(backupPath, cancellationToken).ConfigureAwait(false);
            return new UserDataRestorePreview(
                Path.GetFullPath(backupPath),
                archive.Manifest.CreatedForDataRoot,
                archive.Manifest.Entries,
                archive.Manifest.Entries.Sum(item => item.Length))
            {
                ArchiveSha256 = archiveHash
            };
        }
        finally
        {
            archive.Archive.Dispose();
        }
    }

    public async Task<UserDataRestorePreview> PreviewRestoreAsync(
        string backupPath,
        CancellationToken cancellationToken = default)
    {
        var preview = await ValidateBackupAsync(backupPath, cancellationToken).ConfigureAwait(false);
        return preview with { TargetDataRoot = AppStoragePaths.GetDataRootIdentity(_dataRoot) };
    }

    public Task<UserDataRestoreResult> RestoreAsync(
        string backupPath,
        bool confirmed,
        CancellationToken cancellationToken = default)
    {
        _ = _dataRoot;
        return Task.FromException<UserDataRestoreResult>(
            new InvalidOperationException("Khôi phục UserData cần preview đã bind với archive và data root trước khi xác nhận."));
    }

    public async Task<UserDataRestoreResult> RestoreAsync(
        UserDataRestorePreview preview,
        bool confirmed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (!confirmed)
        {
            throw new InvalidOperationException("Khôi phục UserData cần xác nhận rõ ràng sau khi xem trước phạm vi.");
        }

        var expectedTarget = AppStoragePaths.GetDataRootIdentity(_dataRoot);
        if (!string.Equals(preview.TargetDataRoot, expectedTarget, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Preview backup không thuộc đúng data root đích; hãy tạo preview lại.");
        }

        var archive = await ReadAndValidateArchiveAsync(preview.BackupPath, cancellationToken).ConfigureAwait(false);
        var actualHash = await HashFileAsync(preview.BackupPath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(actualHash, preview.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
        {
            archive.Archive.Dispose();
            throw new InvalidOperationException("File backup đã thay đổi sau preview; không thực hiện restore.");
        }

        using var operationLock = AcquireOperationLock();
        var parent = Directory.GetParent(_dataRoot)?.FullName ?? Path.GetTempPath();
        var staging = Path.Combine(parent, $".iuh-schedule-restore-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        var safetyBackup = Path.Combine(_dataRoot, "Backups", $"before-restore-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.iu hbackup".Replace(" ", string.Empty, StringComparison.Ordinal));
        try
        {
            foreach (var entry in archive.Archive.Entries.Where(item => !string.Equals(item.FullName, BackupManifestName, StringComparison.Ordinal)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = ResolveSafePath(staging, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await using var input = entry.Open();
                await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            }

            safetyBackup = await CreateBackupCoreAsync(safetyBackup, cancellationToken)
                .ConfigureAwait(false);
            await ValidateBackupAsync(safetyBackup, cancellationToken).ConfigureAwait(false);
            ReplaceDataFilesFromStaging(staging, cancellationToken);
            return new UserDataRestoreResult(
                Path.GetFullPath(preview.BackupPath),
                _dataRoot,
                safetyBackup,
                archive.Manifest.Entries.Count);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            archive.Archive.Dispose();
        }
    }

    private static async Task<(ZipArchive Archive, UserDataBackupManifest Manifest)> ReadAndValidateArchiveAsync(
        string backupPath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupPath);
        var fullPath = Path.GetFullPath(backupPath);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("Không tìm thấy bản backup UserData.", fullPath);
        if (new FileInfo(fullPath).Length > MaximumArchiveBytes) throw new InvalidDataException("Bản backup vượt giới hạn dung lượng.");

        var archive = ZipFile.OpenRead(fullPath);
        try
        {
            var allNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries)
            {
                if (!allNames.Add(entry.FullName))
                {
                    throw new InvalidDataException($"Bản backup trùng entry: {entry.FullName}");
                }
            }

            var manifestEntries = archive.Entries
                .Where(entry => string.Equals(entry.FullName, BackupManifestName, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (manifestEntries.Length != 1)
            {
                throw new InvalidDataException("Bản backup phải có đúng một backup-manifest.json.");
            }

            var manifestEntry = manifestEntries[0];
            if (manifestEntry.Length < 0 || manifestEntry.Length > MaximumManifestBytes)
            {
                throw new InvalidDataException("Manifest backup vượt giới hạn kích thước.");
            }

            UserDataBackupManifest? manifest;
            await using (var stream = manifestEntry.Open())
            {
                manifest = await JsonSerializer.DeserializeAsync<UserDataBackupManifest>(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            if (manifest is null
                || manifest.FormatVersion is < 1 or > UserDataBackupManifest.CurrentFormatVersion
                || string.IsNullOrWhiteSpace(manifest.CreatedForDataRoot))
                throw new InvalidDataException("Bản backup dùng định dạng tương lai hoặc không hợp lệ.");
            manifest = manifest with { Entries = manifest.Entries ?? [] };

            var archiveEntries = archive.Entries
                .Where(entry => !string.Equals(entry.FullName, BackupManifestName, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (archiveEntries.Length > MaximumEntryCount)
            {
                throw new InvalidDataException("Backup chứa quá nhiều entry.");
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long totalUncompressedBytes = 0;
            foreach (var entry in archiveEntries)
            {
                ValidateRelativeEntry(entry.FullName);
                if (!names.Add(entry.FullName)) throw new InvalidDataException($"Bản backup trùng entry: {entry.FullName}");
                if (entry.Length > MaximumEntryBytes) throw new InvalidDataException($"Entry quá lớn: {entry.FullName}");
                totalUncompressedBytes = checked(totalUncompressedBytes + entry.Length);
                if (totalUncompressedBytes > MaximumUncompressedBytes)
                {
                    throw new InvalidDataException("Tổng dung lượng giải nén của backup vượt giới hạn.");
                }
            }

            var byName = archiveEntries.ToDictionary(entry => entry.FullName, StringComparer.OrdinalIgnoreCase);
            if (manifest.Entries.Count != archiveEntries.Length)
                throw new InvalidDataException("Manifest không khớp số lượng file trong backup.");

            var manifestNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var expected in manifest.Entries)
            {
                ValidateRelativeEntry(expected.RelativePath);
                if (!manifestNames.Add(expected.RelativePath))
                {
                    throw new InvalidDataException($"Manifest backup trùng entry: {expected.RelativePath}");
                }
                if (expected.Length < 0 || expected.Length > MaximumEntryBytes
                    || !System.Text.RegularExpressions.Regex.IsMatch(expected.Sha256 ?? string.Empty, "^[0-9a-fA-F]{64}$"))
                {
                    throw new InvalidDataException($"Manifest backup không hợp lệ: {expected.RelativePath}.");
                }

                if (!byName.TryGetValue(expected.RelativePath, out var entry))
                    throw new InvalidDataException($"Manifest thiếu entry {expected.RelativePath}.");
                if (entry.Length != expected.Length)
                    throw new InvalidDataException($"Kích thước entry không khớp: {expected.RelativePath}");
                await using var stream = entry.Open();
                var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
                if (!string.Equals(hash, expected.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Hash entry không khớp: {expected.RelativePath}");
            }

            if (!manifestNames.Contains("iuh-schedule.db"))
            {
                throw new InvalidDataException("Backup thiếu iuh-schedule.db; không phải UserData profile hoàn chỉnh.");
            }

            await ValidateDatabaseEntryAsync(byName["iuh-schedule.db"], cancellationToken).ConfigureAwait(false);
            if (byName.TryGetValue("userdata-manifest.json", out var resourceManifestEntry))
            {
                await ValidateResourceManifestAsync(
                    resourceManifestEntry,
                    manifest.CreatedForDataRoot,
                    manifest.Entries,
                    byName,
                    cancellationToken).ConfigureAwait(false);
            }

            return (archive, manifest);
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    private async Task<string?> CreateDatabaseSnapshotAsync(string temporaryDirectory, CancellationToken cancellationToken)
    {
        var database = Path.Combine(_dataRoot, "iuh-schedule.db");
        if (!File.Exists(database)) return null;

        var snapshot = Path.Combine(temporaryDirectory, "iuh-schedule.db");
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = database,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout = 5000; VACUUM INTO $path;";
        command.Parameters.AddWithValue("$path", snapshot);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return snapshot;
    }

    private static async Task ValidateDatabaseEntryAsync(
        ZipArchiveEntry entry,
        CancellationToken cancellationToken)
    {
        if (entry.Length <= 0)
        {
            throw new InvalidDataException("Backup chứa database rỗng.");
        }

        var temporary = Path.Combine(Path.GetTempPath(), $"iuh-schedule-validate-{Guid.NewGuid():N}.db");
        try
        {
            await using (var input = entry.Open())
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            }

            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = temporary,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                Pooling = false
            }.ToString();
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            var command = connection.CreateCommand();
            command.CommandText = "PRAGMA integrity_check;";
            var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Database trong backup không vượt qua SQLite integrity_check.");
            }

            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('app_metadata', 'user_events', 'import_versions');";
            var tableCount = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            if (tableCount < 3)
            {
                throw new InvalidDataException("Database trong backup thiếu schema UserData bắt buộc.");
            }

            command.CommandText = "SELECT metadata_value FROM app_metadata WHERE metadata_key = 'schema_version';";
            var schemaVersion = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            if (schemaVersion is not null
                && (!long.TryParse(schemaVersion, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    || parsed != 1))
            {
                throw new InvalidDataException("Database trong backup dùng schema không tương thích.");
            }

            command.CommandText = "SELECT COUNT(*) FROM import_versions WHERE is_active = 1;";
            var activeCount = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            if (activeCount > 1)
            {
                throw new InvalidDataException("Database trong backup có nhiều phiên bản lịch PDF đang hoạt động.");
            }
        }
        catch (SqliteException exception)
        {
            throw new InvalidDataException("Database trong backup không hợp lệ.", exception);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static async Task ValidateResourceManifestAsync(
        ZipArchiveEntry entry,
        string expectedDataRootPath,
        IReadOnlyList<UserDataBackupEntry> backupEntries,
        Dictionary<string, ZipArchiveEntry> byName,
        CancellationToken cancellationToken)
    {
        if (entry.Length > MaximumManifestBytes)
        {
            throw new InvalidDataException("userdata-manifest.json vượt giới hạn kích thước.");
        }

        UserDataManifest? resourceManifest;
        await using (var stream = entry.Open())
        {
            try
            {
                resourceManifest = await JsonSerializer.DeserializeAsync<UserDataManifest>(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
            {
                throw new InvalidDataException("userdata-manifest.json trong backup bị hỏng.", exception);
            }
        }

        if (resourceManifest is null
            || resourceManifest.SchemaVersion is < 1 or > UserDataManifest.CurrentSchemaVersion
            || string.IsNullOrWhiteSpace(resourceManifest.DataRootId))
        {
            throw new InvalidDataException("userdata-manifest.json trong backup không hợp lệ.");
        }

        var expectedDataRootId = Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes(AppStoragePaths.GetDataRootIdentity(expectedDataRootPath))));
        if (!string.Equals(resourceManifest.DataRootId, expectedDataRootId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("userdata-manifest.json không cùng data root với backup manifest.");
        }

        var backupByName = backupEntries.ToDictionary(item => item.RelativePath, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in resourceManifest.Resources ?? [])
        {
            ValidateRelativeEntry(resource.RelativePath);
            if (!seen.Add(resource.RelativePath)
                || resource.Length < 0
                || !System.Text.RegularExpressions.Regex.IsMatch(resource.Sha256 ?? string.Empty, "^[0-9a-fA-F]{64}$"))
            {
                throw new InvalidDataException("userdata-manifest.json chứa resource trùng hoặc không hợp lệ.");
            }

            if (!byName.ContainsKey(resource.RelativePath)
                || !backupByName.TryGetValue(resource.RelativePath, out var expected)
                || expected.Length != resource.Length
                || !string.Equals(expected.Sha256, resource.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Resource trong userdata-manifest.json không khớp backup: {resource.RelativePath}");
            }
        }
    }

    private FileStream AcquireOperationLock()
    {
        var lockPath = Path.Combine(_dataRoot, OperationLockName);
        Directory.CreateDirectory(_dataRoot);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }

    private BackupSource[] EnumerateBackupEntries(string? databaseSnapshot)
    {
        var result = new List<BackupSource>();
        if (databaseSnapshot is not null)
        {
            result.Add(new BackupSource(
                databaseSnapshot,
                "iuh-schedule.db",
                new UserDataBackupEntry("iuh-schedule.db", new FileInfo(databaseSnapshot).Length, HashFile(databaseSnapshot))));
        }

        var database = Path.Combine(_dataRoot, "iuh-schedule.db");
        var backupRoot = Path.Combine(_dataRoot, "Backups") + Path.DirectorySeparatorChar;
        foreach (var file in EnumerateRegularFiles(_dataRoot))
        {
            var fullFile = Path.GetFullPath(file);
            if (string.Equals(fullFile, database, StringComparison.OrdinalIgnoreCase)
                || fullFile.StartsWith(backupRoot, StringComparison.OrdinalIgnoreCase)
                || fullFile.EndsWith(".db-wal", StringComparison.OrdinalIgnoreCase)
                || fullFile.EndsWith(".db-shm", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fullFile, Path.Combine(_dataRoot, OperationLockName), StringComparison.OrdinalIgnoreCase)
                || string.Equals(fullFile, Path.Combine(_dataRoot, "userdata-manifest.lock"), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var relative = ToZipPath(Path.GetRelativePath(_dataRoot, fullFile));
            if (string.Equals(relative, BackupManifestName, StringComparison.OrdinalIgnoreCase)) continue;
            var info = new FileInfo(fullFile);
            if (info.Length > MaximumEntryBytes) throw new InvalidDataException($"UserData file quá lớn: {relative}");
            result.Add(new BackupSource(fullFile, relative, new UserDataBackupEntry(relative, info.Length, HashFile(fullFile))));
        }

        return result.OrderBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IEnumerable<string> EnumerateRegularFiles(string root)
    {
        if (!Directory.Exists(root)) yield break;
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            EnsureNotReparsePoint(entry);
            if (Directory.Exists(entry))
            {
                if (string.Equals(Path.GetFileName(entry), "Backups", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetFileName(entry), ToolDirectoryName, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var nested in EnumerateRegularFiles(entry)) yield return nested;
            }
            else
            {
                yield return entry;
            }
        }
    }

    private void ReplaceDataFilesFromStaging(string staging, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_dataRoot);
        var parent = Directory.GetParent(_dataRoot)?.FullName ?? Path.GetTempPath();
        var rollback = Path.Combine(parent, $".iuh-schedule-rollback-{Guid.NewGuid():N}");
        var originalEntries = Directory.EnumerateFileSystemEntries(_dataRoot)
            .Where(entry => !string.Equals(Path.GetFullPath(entry), Path.Combine(_dataRoot, "Backups"), StringComparison.OrdinalIgnoreCase)
                && !string.Equals(Path.GetFullPath(entry), Path.Combine(_dataRoot, OperationLockName), StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var stagedEntries = Directory.EnumerateFileSystemEntries(staging).ToArray();
        Directory.CreateDirectory(rollback);
        var movedOriginals = new List<(string Source, string Destination)>();
        var movedStaged = new List<string>();
        try
        {
            foreach (var entry in originalEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var full = Path.GetFullPath(entry);
                EnsureNotReparsePoint(full);
                var destination = Path.Combine(rollback, Path.GetFileName(full));
                MoveEntry(full, destination);
                movedOriginals.Add((full, destination));
            }

            foreach (var source in stagedEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = Path.Combine(_dataRoot, Path.GetFileName(source));
                MoveEntry(source, destination);
                movedStaged.Add(destination);
            }

            Directory.Delete(rollback, recursive: true);
        }
        catch
        {
            foreach (var destination in movedStaged.AsEnumerable().Reverse())
            {
                try { DeleteEntry(destination); } catch { }
            }

            foreach (var original in movedOriginals.AsEnumerable().Reverse())
            {
                try { MoveEntry(original.Destination, original.Source); } catch { }
            }

            throw;
        }
        finally
        {
            if (Directory.Exists(rollback)) Directory.Delete(rollback, recursive: true);
        }
    }

    private static void MoveEntry(string source, string destination)
    {
        if (Directory.Exists(source)) Directory.Move(source, destination);
        else File.Move(source, destination);
    }

    private static void DeleteEntry(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        else if (File.Exists(path)) File.Delete(path);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source))
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: false);
    }

    private void EnsureBackupDestinationIsSafe(string destination)
    {
        var root = _dataRoot + Path.DirectorySeparatorChar;
        if (destination.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            && !destination.StartsWith(Path.Combine(_dataRoot, "Backups") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Backup phải nằm ngoài UserData hoặc trong thư mục Backups của chính UserData.");
        }
    }

    private static string ResolveSafePath(string root, string relative)
    {
        ValidateRelativeEntry(relative);
        var fullRoot = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        var resolved = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!resolved.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Entry backup vượt ra ngoài thư mục tạm.");
        return resolved;
    }

    private static void ValidateRelativeEntry(string entry)
    {
        if (string.IsNullOrWhiteSpace(entry) || entry.StartsWith('/') || Path.IsPathRooted(entry))
            throw new InvalidDataException($"Entry backup không an toàn: {entry}");
        var parts = entry.Split('/', '\\');
        if (parts.Any(part => part.Length == 0 || part == "." || part == ".." || part.Contains(':', StringComparison.Ordinal)))
            throw new InvalidDataException($"Entry backup không an toàn: {entry}");
        if (parts[0].Equals("Backups", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Backup không được chứa backup lồng nhau.");
    }

    private static void EnsureNotReparsePoint(string path)
    {
        var attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Không thao tác trên reparse point trong UserData: {path}");
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static string ToZipPath(string path) => path.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');

    private sealed record BackupSource(string FullPath, string RelativePath, UserDataBackupEntry Entry);
}
