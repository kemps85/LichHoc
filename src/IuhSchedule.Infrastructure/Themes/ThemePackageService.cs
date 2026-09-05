using System.IO.Compression;
using System.Text.Json;
using IuhSchedule.Core.Themes;

namespace IuhSchedule.Infrastructure.Themes;

public static class ThemePackageService
{
    private const long MaximumPackageBytes = 100L * 1024L * 1024L;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static async Task ExportAsync(
        UiThemeDefinition theme,
        string packagePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(theme);
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePath);
        var fullPath = Path.GetFullPath(packagePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        theme.Validate();
        ValidateThemeAssets(theme);
        var assetEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string PackageAsset(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return string.Empty;
            if (assetEntries.TryGetValue(path, out var existing)) return existing;
            var entry = $"assets/{Guid.NewGuid():N}{Path.GetExtension(path)}";
            assetEntries[path] = entry;
            return entry;
        }

        var packagedTheme = theme with
        {
            BackgroundValue = theme.BackgroundKind == ThemeBackgroundKind.Image
                ? PackageAsset(theme.BackgroundValue)
                : theme.BackgroundValue,
            Layers = theme.Layers.Select(layer => layer with { AssetPath = PackageAsset(layer.AssetPath) }).ToArray()
        };

        var temporaryPath = fullPath + $".{Guid.NewGuid():N}.staged";
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false))
            {
                var manifestEntry = archive.CreateEntry("theme.json", CompressionLevel.Optimal);
                await using (var manifestStream = manifestEntry.Open())
                {
                    await JsonSerializer.SerializeAsync(manifestStream, packagedTheme, JsonOptions, cancellationToken).ConfigureAwait(false);
                }

                foreach (var pair in assetEntries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = archive.CreateEntry(pair.Value, CompressionLevel.Optimal);
                    await using var source = new FileStream(pair.Key, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                    await using var destination = entry.Open();
                    await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
                }
            }

            File.Move(temporaryPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    public static async Task<UiThemeDefinition> ImportAsync(
        string packagePath,
        string destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        var importRoot = Path.Combine(Path.GetFullPath(destinationDirectory), $"Imported-{Guid.NewGuid():N}");
        Directory.CreateDirectory(importRoot);
        try
        {
            using var archive = ZipFile.OpenRead(packagePath);
            if (archive.Entries.Any(entry => entry.Length > MaximumPackageBytes)
                || archive.Entries.Sum(entry => entry.Length) > MaximumPackageBytes)
            {
                throw new InvalidDataException("Theme lớn hơn giới hạn 100 MB.");
            }

            foreach (var entry in archive.Entries)
            {
                var isManifest = string.Equals(entry.FullName, "theme.json", StringComparison.Ordinal);
                var isAsset = entry.FullName.StartsWith("assets/", StringComparison.Ordinal);
                if (!isManifest && !isAsset)
                {
                    throw new InvalidDataException($"Theme chứa entry ngoài phạm vi cho phép: {entry.FullName}.");
                }
            }

            var manifestEntry = archive.GetEntry("theme.json")
                                ?? throw new InvalidDataException("Theme thiếu file theme.json.");
            UiThemeDefinition packagedTheme;
            await using (var manifest = manifestEntry.Open())
            {
                using var manifestReader = new StreamReader(manifest);
                var manifestJson = await manifestReader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                packagedTheme = UiThemeDefinition.FromJson(manifestJson);
            }

            foreach (var entry in archive.Entries.Where(entry => entry.FullName.StartsWith("assets/", StringComparison.Ordinal)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = ResolveSafePath(importRoot, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                entry.ExtractToFile(destination, overwrite: false);
            }

            string ResolveAsset(string path)
            {
                if (string.IsNullOrWhiteSpace(path)) return string.Empty;
                if (Path.IsPathRooted(path) || !path.StartsWith("assets/", StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Theme chứa đường dẫn ảnh không an toàn.");
                }

                var resolved = ResolveSafePath(importRoot, path);
                if (!File.Exists(resolved)) throw new InvalidDataException($"Theme thiếu ảnh {path}.");
                return resolved;
            }

            return packagedTheme with
            {
                BackgroundValue = packagedTheme.BackgroundKind == ThemeBackgroundKind.Image
                    ? ResolveAsset(packagedTheme.BackgroundValue)
                    : packagedTheme.BackgroundValue,
                Layers = packagedTheme.Layers.Select(layer => layer with { AssetPath = ResolveAsset(layer.AssetPath) }).ToArray()
            };
        }
        catch
        {
            if (Directory.Exists(importRoot)) Directory.Delete(importRoot, recursive: true);
            throw;
        }
    }

    private static string ResolveSafePath(string root, string relativePath)
    {
        var fullRoot = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        var destination = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!destination.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Theme cố ghi file ra ngoài thư mục cho phép.");
        }

        return destination;
    }

    private static void ValidateThemeAssets(UiThemeDefinition theme)
    {
        var paths = theme.Layers.Select(layer => layer.AssetPath)
            .Append(theme.BackgroundKind == ThemeBackgroundKind.Image ? theme.BackgroundValue : string.Empty)
            .Where(path => !string.IsNullOrWhiteSpace(path));
        foreach (var path in paths)
        {
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"Không tìm thấy asset theme: {path}", path);
            }

            if (new FileInfo(path).Length > MaximumPackageBytes)
            {
                throw new InvalidDataException($"Asset theme quá lớn: {path}");
            }
        }
    }
}
