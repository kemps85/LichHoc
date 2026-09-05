using System.Security.Cryptography;
using System.Text.Json;
using IuhSchedule.Core.Importing;
using IuhSchedule.Core.Themes;

namespace IuhSchedule.Infrastructure.Persistence;

public sealed record ManagedUserResource(
    string Id,
    string Kind,
    string RelativePath,
    string Sha256,
    long Length,
    string OriginalName,
    DateTimeOffset ImportedAt);

public sealed record UserDataManifest(
    int SchemaVersion,
    string DataRootId,
    IReadOnlyList<ManagedUserResource> Resources)
{
    public const int CurrentSchemaVersion = 1;
}

/// <summary>
/// Copies only files explicitly selected/imported by the user into the
/// application-owned UserData root. Theme references are stored relative to
/// that root, while old absolute references remain readable and are adopted on
/// the next successful save.
/// </summary>
public sealed class UserDataResourceStore
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new() { WriteIndented = true };
    private const string ManifestFileName = "userdata-manifest.json";
    private const string ManifestLockFileName = "userdata-manifest.lock";
    private readonly string _root;
    private readonly string _manifestPath;
    private readonly string _manifestLockPath;
    private readonly object _manifestGate = new();

    public UserDataResourceStore(string dataRoot)
    {
        _root = AppStoragePaths.NormalizeDataDirectory(dataRoot);
        _manifestPath = Path.Combine(_root, ManifestFileName);
        _manifestLockPath = Path.Combine(_root, ManifestLockFileName);
        Directory.CreateDirectory(_root);
    }

    public string Root => _root;
    public string ThemeAssetsDirectory => Path.Combine(_root, "ThemeAssets");
    public string ImportedFilesDirectory => Path.Combine(_root, "ImportedFiles");
    public string ImportedThemesDirectory => Path.Combine(_root, "ImportedThemes");
    public string ManifestPath => _manifestPath;

    public ManagedUserResource PreserveImportPdf(ImportResult import, string sourcePath)
    {
        ArgumentNullException.ThrowIfNull(import);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        var bytes = import.SourceSnapshotBytes ?? File.ReadAllBytes(sourcePath);
        return PreserveBytes(bytes, "pdf", Path.GetFileName(sourcePath), import.DocumentHash);
    }

    public ManagedUserResource PreserveThemeAsset(string sourcePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        var fullPath = Path.GetFullPath(sourcePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("Không tìm thấy ảnh người dùng đã chọn.", fullPath);
        }

        return PreserveBytes(File.ReadAllBytes(fullPath), "theme", Path.GetFileName(fullPath), expectedHash: null);
    }

    public UiThemeDefinition AdoptThemeAssets(UiThemeDefinition theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        var result = theme.Normalize();
        if (result.BackgroundKind == ThemeBackgroundKind.Image)
        {
            result = result with { BackgroundValue = AdoptPath(result.BackgroundValue) };
        }

        return result with
        {
            Layers = result.Layers.Select(layer => layer with { AssetPath = AdoptPath(layer.AssetPath) }).ToArray()
        };
    }

    public UiThemeDefinition ResolveThemeAssets(UiThemeDefinition theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        var result = theme.Normalize();
        if (result.BackgroundKind == ThemeBackgroundKind.Image)
        {
            result = result with { BackgroundValue = ResolveAssetPath(result.BackgroundValue) };
        }

        return result with
        {
            Layers = result.Layers.Select(layer => layer with { AssetPath = ResolveAssetPath(layer.AssetPath) }).ToArray()
        };
    }

    public string ResolveAssetPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        if (Path.IsPathRooted(path)) return Path.GetFullPath(path);
        return ResolveContainedPath(path);
    }

    public UserDataManifest ReadManifest()
    {
        lock (_manifestGate)
        {
            if (!File.Exists(_manifestPath))
            {
                return new UserDataManifest(UserDataManifest.CurrentSchemaVersion, GetRootId(), []);
            }

            try
            {
                var manifest = JsonSerializer.Deserialize<UserDataManifest>(File.ReadAllText(_manifestPath));
                if (manifest is null || manifest.SchemaVersion > UserDataManifest.CurrentSchemaVersion)
                {
                    throw new InvalidDataException("Manifest UserData không tương thích.");
                }

                // Older migration markers used an empty JSON object as a
                // placeholder. Treat that exact legacy shape as an empty
                // manifest, while still rejecting malformed non-empty data.
                if (manifest.SchemaVersion == 0
                    && string.IsNullOrWhiteSpace(manifest.DataRootId)
                    && manifest.Resources is null)
                {
                    return new UserDataManifest(UserDataManifest.CurrentSchemaVersion, GetRootId(), []);
                }

                var normalized = manifest with { Resources = manifest.Resources ?? [] };
                if (normalized.SchemaVersion < 1)
                {
                    throw new InvalidDataException("Manifest UserData không hợp lệ.");
                }

                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var resource in normalized.Resources)
                {
                    if (!paths.Add(resource.RelativePath)
                        || string.IsNullOrWhiteSpace(resource.RelativePath)
                        || resource.Length < 0
                        || !System.Text.RegularExpressions.Regex.IsMatch(resource.Sha256 ?? string.Empty, "^[0-9a-fA-F]{64}$"))
                    {
                        throw new InvalidDataException("Manifest UserData chứa resource trùng hoặc không hợp lệ.");
                    }

                    ResolveContainedPath(resource.RelativePath);
                }

                return normalized;
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("Manifest UserData bị hỏng; dữ liệu gốc vẫn được giữ nguyên.", exception);
            }
        }
    }

    public void ValidateManagedResources()
    {
        foreach (var resource in ReadManifest().Resources)
        {
            var path = ResolveContainedPath(resource.RelativePath);
            if (!File.Exists(path))
            {
                throw new InvalidDataException($"Resource UserData bị thiếu: {resource.RelativePath}");
            }

            EnsureManagedFileIntegrity(path, resource.Sha256, resource.Length);
        }
    }

    private ManagedUserResource PreserveBytes(byte[] bytes, string kind, string originalName, string? expectedHash)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (expectedHash is not null && !string.Equals(hash, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("File nguồn đã thay đổi sau khi PDF được phân tích; không lưu kết quả lệch snapshot.");
        }

        var extension = Path.GetExtension(originalName);
        if (string.IsNullOrWhiteSpace(extension)) extension = kind == "pdf" ? ".pdf" : ".bin";
        var directoryName = kind == "pdf" ? "ImportedFiles" : "ThemeAssets";
        var directory = Path.Combine(_root, directoryName);
        Directory.CreateDirectory(directory);
        EnsureNoReparsePoints(directory);
        var fileName = $"{hash}{extension.ToLowerInvariant()}";
        var destination = Path.Combine(directory, fileName);
        EnsureNoReparsePoints(destination);
        if (File.Exists(destination))
        {
            EnsureManagedFileIntegrity(destination, hash, bytes.LongLength);
        }
        else
        {
            var temporary = destination + $".{Guid.NewGuid():N}.staged";
            try
            {
                File.WriteAllBytes(temporary, bytes);
                if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(temporary))), hash, StringComparison.Ordinal))
                {
                    throw new IOException("Không kiểm tra được hash file UserData sau khi ghi.");
                }
                File.Move(temporary, destination, overwrite: false);
            }
            catch (IOException) when (File.Exists(destination))
            {
                // Another operation imported the same content concurrently.
                if (File.Exists(temporary)) File.Delete(temporary);
                EnsureManagedFileIntegrity(destination, hash, bytes.LongLength);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        var relative = ToRelativePath(Path.Combine(directoryName, fileName));
        var resource = new ManagedUserResource(
            hash,
            kind,
            relative,
            hash,
            bytes.LongLength,
            Path.GetFileName(originalName),
            DateTimeOffset.UtcNow);
        UpdateManifest(resource);
        return resource;
    }

    private string AdoptPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        if (!Path.IsPathRooted(path))
        {
            return ResolveContainedPath(path, returnRelative: true);
        }

        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath)) return fullPath;
        return PreserveThemeAsset(fullPath).RelativePath;
    }

    private string ResolveContainedPath(string relativePath, bool returnRelative = false)
    {
        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar);
        var rootWithSeparator = _root + Path.DirectorySeparatorChar;
        var resolved = Path.GetFullPath(Path.Combine(_root, normalized));
        if (!resolved.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Đường dẫn UserData vượt ra ngoài data root.");
        }

        EnsureNoReparsePoints(resolved);
        return returnRelative ? ToRelativePath(Path.GetRelativePath(_root, resolved)) : resolved;
    }

    private void EnsureNoReparsePoints(string path)
    {
        var root = new DirectoryInfo(_root);
        var relative = Path.GetRelativePath(_root, Path.GetFullPath(path));
        var current = root.FullName;
        if (!string.Equals(relative, ".", StringComparison.Ordinal))
        {
            foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (string.IsNullOrWhiteSpace(segment)) continue;
                current = Path.Combine(current, segment);
                if ((File.Exists(current) || Directory.Exists(current))
                    && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                {
                    throw new IOException($"Không thao tác qua reparse point trong UserData: {current}");
                }
            }
        }
    }

    private void UpdateManifest(ManagedUserResource resource)
    {
        lock (_manifestGate)
        {
            using var manifestLock = AcquireManifestLock();
            var current = ReadManifest();
            var resources = current.Resources
                .Where(item => !string.Equals(item.RelativePath, resource.RelativePath, StringComparison.OrdinalIgnoreCase))
                .Append(resource)
                .OrderBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var next = current with { Resources = resources };
            var temporary = _manifestPath + $".{Guid.NewGuid():N}.staged";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(next, ManifestJsonOptions));
                File.Move(temporary, _manifestPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    /// <summary>
    /// Removes only manifest entries whose managed file no longer exists. A
    /// present but corrupt file is retained so backup/recovery validation can
    /// report it instead of silently forgetting a recoverable reference.
    /// </summary>
    public int PruneMissingResources()
    {
        lock (_manifestGate)
        {
            using var manifestLock = AcquireManifestLock();
            var current = ReadManifest();
            var kept = current.Resources
                .Where(resource => File.Exists(ResolveContainedPath(resource.RelativePath)))
                .ToArray();
            if (kept.Length == current.Resources.Count)
            {
                return 0;
            }

            WriteManifest(current with { Resources = kept });
            return current.Resources.Count - kept.Length;
        }
    }

    private FileStream AcquireManifestLock()
    {
        Directory.CreateDirectory(_root);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try
            {
                return new FileStream(_manifestLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(25);
            }
        }
    }

    private void WriteManifest(UserDataManifest manifest)
    {
        var temporary = _manifestPath + $".{Guid.NewGuid():N}.staged";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(manifest, ManifestJsonOptions));
            File.Move(temporary, _manifestPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static void EnsureManagedFileIntegrity(string path, string expectedHash, long expectedLength)
    {
        var info = new FileInfo(path);
        if (info.Length != expectedLength
            || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))), expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"File UserData content-addressed bị thay đổi hoặc hỏng: {path}");
        }
    }

    private string GetRootId() => Convert.ToHexStringLower(SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(AppStoragePaths.GetDataRootIdentity(_root))));

    private static string ToRelativePath(string path) =>
        path.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');
}
