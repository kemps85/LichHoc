using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IuhSchedule.Core.Importing;
using IuhSchedule.Core.Models;
using IuhSchedule.Infrastructure.Persistence;

namespace IuhSchedule.Tests;

public sealed class UserDataPersistenceTests
{
    [Fact]
    public async Task ManagedResourceUsesExactPdfSnapshotAndRelativeManifestPath()
    {
        var root = NewDirectory("iuh-userdata-resource");
        try
        {
            var source = Path.Combine(root, "selected.pdf");
            var snapshot = Encoding.UTF8.GetBytes("%PDF-snapshot");
            await File.WriteAllBytesAsync(source, Encoding.UTF8.GetBytes("%PDF-changed-after-parse"));
            var hash = Convert.ToHexStringLower(SHA256.HashData(snapshot));
            var import = new ImportResult("test-parser", hash, [], [], TimeSpan.Zero)
            {
                SourceSnapshotBytes = snapshot,
                SourceFilePath = source
            };

            var resources = new UserDataResourceStore(Path.Combine(root, "UserData"));
            var managed = resources.PreserveImportPdf(import, source);

            Assert.Equal("ImportedFiles/" + hash + ".pdf", managed.RelativePath);
            Assert.Equal(snapshot, await File.ReadAllBytesAsync(Path.Combine(resources.Root, managed.RelativePath.Replace('/', Path.DirectorySeparatorChar))));
            Assert.Equal(hash, resources.ReadManifest().Resources.Single().Sha256);

            await File.WriteAllTextAsync(
                Path.Combine(resources.Root, managed.RelativePath.Replace('/', Path.DirectorySeparatorChar)),
                "tampered");
            await Assert.ThrowsAsync<InvalidDataException>(() => Task.Run(() => resources.PreserveImportPdf(import, source)));
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ManagedResourceCleanupRemovesOnlyMissingManifestEntries()
    {
        var root = NewDirectory("iuh-userdata-resource-cleanup");
        try
        {
            var source = Path.Combine(root, "theme.png");
            await File.WriteAllBytesAsync(source, [1, 2, 3]);
            var resources = new UserDataResourceStore(Path.Combine(root, "UserData"));
            var managed = resources.PreserveThemeAsset(source);
            var managedPath = Path.Combine(resources.Root, managed.RelativePath.Replace('/', Path.DirectorySeparatorChar));

            File.WriteAllBytes(managedPath, [9, 9, 9]);
            Assert.Throws<InvalidDataException>(() => resources.ValidateManagedResources());
            Assert.Equal(0, resources.PruneMissingResources());
            Assert.Single(resources.ReadManifest().Resources);

            File.Delete(managedPath);
            Assert.Equal(1, resources.PruneMissingResources());
            Assert.Empty(resources.ReadManifest().Resources);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public async Task BackupPreviewRequiresConfirmationAndRestoresToSafetyBackup()
    {
        var root = NewDirectory("iuh-userdata-backup");
        var outsideBackup = Path.Combine(root, "backup.iuhbackup");
        try
        {
            var dataRoot = Path.Combine(root, "UserData");
            var store = new SqliteScheduleStore(Path.Combine(dataRoot, "iuh-schedule.db"));
            await store.InitializeAsync();
            await File.WriteAllTextAsync(Path.Combine(dataRoot, "profile-note.txt"), "before");

            var backupService = new UserDataBackupService(dataRoot);
            await backupService.CreateBackupAsync(outsideBackup);
            var preview = await backupService.PreviewRestoreAsync(outsideBackup);
            Assert.Contains(preview.Entries, item => item.RelativePath == "profile-note.txt");
            await Assert.ThrowsAsync<InvalidOperationException>(() => backupService.RestoreAsync(preview, confirmed: false));
            await Assert.ThrowsAsync<InvalidOperationException>(() => backupService.RestoreAsync(outsideBackup, confirmed: true));

            await File.WriteAllTextAsync(Path.Combine(dataRoot, "profile-note.txt"), "after");
            var restored = await backupService.RestoreAsync(preview, confirmed: true);

            Assert.Equal("before", await File.ReadAllTextAsync(Path.Combine(dataRoot, "profile-note.txt")));
            Assert.True(File.Exists(restored.SafetyBackupPath));
            Assert.True(restored.RestoredFileCount >= 2);
            Assert.True(File.Exists(Path.Combine(dataRoot, "iuh-schedule.db")));
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public async Task BackupValidatorRejectsDuplicateManifestAndInvalidDatabase()
    {
        var root = NewDirectory("iuh-userdata-hostile-backup");
        try
        {
            var duplicatePath = Path.Combine(root, "duplicate.iuhbackup");
            var bytesA = Encoding.UTF8.GetBytes("A");
            var bytesB = Encoding.UTF8.GetBytes("B");
            var hashA = Convert.ToHexStringLower(SHA256.HashData(bytesA));
            var hashB = Convert.ToHexStringLower(SHA256.HashData(bytesB));
            var manifest = new UserDataBackupManifest(
                UserDataBackupManifest.CurrentFormatVersion,
                "root",
                DateTimeOffset.UtcNow,
                [
                    new UserDataBackupEntry("a.txt", bytesA.Length, hashA),
                    new UserDataBackupEntry("a.txt", bytesA.Length, hashA)
                ]);
            await CreateArchiveAsync(duplicatePath, manifest, ("a.txt", bytesA), ("b.txt", bytesB));

            await Assert.ThrowsAsync<InvalidDataException>(() => UserDataBackupService.ValidateBackupAsync(duplicatePath));

            var invalidDatabasePath = Path.Combine(root, "invalid-db.iuhbackup");
            var invalidDb = Encoding.UTF8.GetBytes("not sqlite");
            var invalidManifest = new UserDataBackupManifest(
                UserDataBackupManifest.CurrentFormatVersion,
                "root",
                DateTimeOffset.UtcNow,
                [new UserDataBackupEntry("iuh-schedule.db", invalidDb.Length, Convert.ToHexStringLower(SHA256.HashData(invalidDb)))]);
            await CreateArchiveAsync(invalidDatabasePath, invalidManifest, ("iuh-schedule.db", invalidDb));

            await Assert.ThrowsAsync<InvalidDataException>(() => UserDataBackupService.ValidateBackupAsync(invalidDatabasePath));
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public async Task RestoreRejectsArchiveChangedAfterPreview()
    {
        var root = NewDirectory("iuh-userdata-stale-preview");
        try
        {
            var dataRoot = Path.Combine(root, "UserData");
            var store = new SqliteScheduleStore(Path.Combine(dataRoot, "iuh-schedule.db"));
            await store.InitializeAsync();
            await File.WriteAllTextAsync(Path.Combine(dataRoot, "profile-note.txt"), "before");
            var backupPath = Path.Combine(root, "backup.iuhbackup");
            var replacementPath = Path.Combine(root, "replacement.iuhbackup");
            var service = new UserDataBackupService(dataRoot);
            await service.CreateBackupAsync(backupPath);
            var preview = await service.PreviewRestoreAsync(backupPath);
            await File.WriteAllTextAsync(Path.Combine(dataRoot, "profile-note.txt"), "replacement");
            await service.CreateBackupAsync(replacementPath);
            File.Copy(replacementPath, backupPath, overwrite: true);

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreAsync(preview, confirmed: true));
            Assert.Equal("replacement", await File.ReadAllTextAsync(Path.Combine(dataRoot, "profile-note.txt")));
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    private static async Task CreateArchiveAsync(
        string path,
        UserDataBackupManifest manifest,
        params (string Name, byte[] Bytes)[] entries)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false);
        foreach (var item in entries)
        {
            var entry = archive.CreateEntry(item.Name);
            await using var output = entry.Open();
            await output.WriteAsync(item.Bytes);
        }

        var manifestEntry = archive.CreateEntry("backup-manifest.json");
        await using var manifestStream = manifestEntry.Open();
        await JsonSerializer.SerializeAsync(manifestStream, manifest);
    }

    [Fact]
    public async Task LegacyPortableDataIsCopiedWithoutDeletingSource()
    {
        var root = NewDirectory("iuh-userdata-migration");
        try
        {
            var executableDirectory = Path.Combine(root, "portable-app");
            var legacyRoot = Path.Combine(executableDirectory, "Data");
            var targetRoot = Path.Combine(root, "LocalAppData", "IUHSchedule");
            Directory.CreateDirectory(legacyRoot);
            var legacyStore = new SqliteScheduleStore(Path.Combine(legacyRoot, "iuh-schedule.db"));
            await legacyStore.InitializeAsync();
            var start = new DateTimeOffset(2026, 8, 24, 9, 0, 0, TimeSpan.FromHours(7));
            var manual = new ScheduleEvent
            {
                CourseName = "Legacy",
                Start = start,
                End = start.AddHours(1),
                SourceKind = ScheduleSourceKind.Manual
            };
            await legacyStore.SaveUserEventAsync(manual);
            await File.WriteAllTextAsync(Path.Combine(legacyRoot, "userdata-manifest.json"), "{}");

            var result = await UserDataMigrationService.MigrateLegacyIfNeededAsync(targetRoot, executableDirectory);
            Assert.True(result.Migrated);
            Assert.Equal(AppStoragePaths.NormalizeDataDirectory(legacyRoot), result.SourceDataRoot);
            Assert.True(File.Exists(Path.Combine(legacyRoot, "iuh-schedule.db")));
            Assert.True(File.Exists(Path.Combine(targetRoot, "iuh-schedule.db")));
            Assert.True(File.Exists(Path.Combine(targetRoot, "userdata-manifest.json")));
            var migratedStore = new SqliteScheduleStore(Path.Combine(targetRoot, "iuh-schedule.db"));
            await migratedStore.InitializeAsync();
            Assert.Single(await migratedStore.GetEventsAsync(), item => item.CourseName == "Legacy");
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    private static string NewDirectory(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }
}
