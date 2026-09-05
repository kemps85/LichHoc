using IuhSchedule.Core.Themes;

namespace IuhSchedule.Infrastructure.Themes;

/// <summary>
/// Owns the conservative cleanup rule for theme assets. Only files directly
/// under the app-owned asset directory are candidates, and every supplied
/// theme is treated as a live reference while a transition is in progress.
/// </summary>
public static class ThemeAssetReferenceService
{
    public static IReadOnlySet<string> CollectReferencedAssets(params UiThemeDefinition[] themes)
    {
        ArgumentNullException.ThrowIfNull(themes);
        return themes
            .Where(theme => theme is not null)
            .SelectMany(theme => theme.Layers.Select(layer => layer.AssetPath)
                .Append(theme.BackgroundKind == ThemeBackgroundKind.Image ? theme.BackgroundValue : string.Empty))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(GetFullPathOrEmpty)
            .Where(path => path.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static int CleanupUnusedAssets(string assetsDirectory, params UiThemeDefinition[] liveThemes)
        => CleanupUnusedAssets(assetsDirectory, Path.GetDirectoryName(Path.GetFullPath(assetsDirectory)) ?? string.Empty, liveThemes);

    public static int CleanupUnusedAssets(
        string assetsDirectory,
        string referenceRoot,
        params UiThemeDefinition[] liveThemes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetsDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(referenceRoot);
        var fullDirectory = Path.GetFullPath(assetsDirectory);
        if (!Directory.Exists(fullDirectory))
        {
            return 0;
        }

        var referenced = CollectReferencedAssets(referenceRoot, liveThemes);
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(fullDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            var fullFile = Path.GetFullPath(file);
            if (referenced.Contains(fullFile))
            {
                continue;
            }

            try
            {
                File.Delete(fullFile);
                removed++;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return removed;
    }

    public static IReadOnlySet<string> CollectReferencedAssets(string referenceRoot, params UiThemeDefinition[] themes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(referenceRoot);
        ArgumentNullException.ThrowIfNull(themes);
        var root = Path.GetFullPath(referenceRoot);
        return themes
            .Where(theme => theme is not null)
            .SelectMany(theme => theme.Layers.Select(layer => layer.AssetPath)
                .Append(theme.BackgroundKind == ThemeBackgroundKind.Image ? theme.BackgroundValue : string.Empty))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.IsPathRooted(path) ? path : Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)))
            .Select(GetFullPathOrEmpty)
            .Where(path => path.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static string GetFullPathOrEmpty(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (ArgumentException) { return string.Empty; }
        catch (NotSupportedException) { return string.Empty; }
    }
}
