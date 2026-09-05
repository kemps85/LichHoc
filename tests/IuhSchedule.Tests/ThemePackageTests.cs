using IuhSchedule.Core.Themes;
using IuhSchedule.Infrastructure.Themes;
using System.IO.Compression;
using System.Text;

namespace IuhSchedule.Tests;

public sealed class ThemePackageTests
{
    [Fact]
    public void DefaultThemeStartsWithoutCustomBackgroundOrLayers()
    {
        var theme = UiThemeDefinition.Default.Normalize();

        Assert.Equal(ThemeBackgroundKind.SolidColor, theme.BackgroundKind);
        Assert.Equal("#F7F8FC", theme.BackgroundValue);
        Assert.Empty(theme.Layers);
    }

    [Fact]
    public void LegacyThemeMigratesSurfaceOpacityIntoSeparateUiLayers()
    {
        const string legacyJson = """
            {
              "Name": "Theme cũ",
              "BackgroundKind": 1,
              "BackgroundValue": "#1E293B",
              "SecondaryBackgroundValue": "#334155",
              "SurfaceOpacity": 0.62,
              "SidebarMode": 1,
              "Layers": []
            }
            """;

        var theme = UiThemeDefinition.FromJson(legacyJson);

        Assert.Equal(UiThemeDefinition.CurrentSchemaVersion, theme.SchemaVersion);
        Assert.Equal(0.62d, theme.AppOpacity, 3);
        Assert.Equal(0.62d * 0.84d, theme.CalendarOpacity, 3);
        Assert.Equal(SidebarMode.IconOnly, theme.SidebarMode);
    }

    [Fact]
    public async Task PackageRoundTripCopiesAssetsAndKeepsScheduleDataOut()
    {
        var root = Path.Combine(Path.GetTempPath(), $"iuh-theme-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var asset = Path.Combine(root, "sticker.png");
            await File.WriteAllBytesAsync(asset, [137, 80, 78, 71]);
            var theme = new UiThemeDefinition
            {
                Name = "Theme test",
                BackgroundKind = ThemeBackgroundKind.Image,
                BackgroundValue = asset,
                Layers = [new ThemeImageLayer
                {
                    Name = "Sticker",
                    AssetPath = asset,
                    AnchorMode = ThemeImageAnchorMode.Calendar,
                    AnchorDay = 2.35d,
                    AnchorMinutes = 780d,
                    X = 0.2d,
                    Y = 0.3d
                }]
            };
            var package = Path.Combine(root, "theme.iuhtheme");
            await ThemePackageService.ExportAsync(theme, package);
            var imported = await ThemePackageService.ImportAsync(package, Path.Combine(root, "imports"));

            Assert.Equal("Theme test", imported.Name);
            Assert.Equal(ThemeBackgroundKind.Image, imported.BackgroundKind);
            Assert.True(File.Exists(imported.BackgroundValue));
            var layer = Assert.Single(imported.Layers);
            Assert.True(File.Exists(layer.AssetPath));
            Assert.Equal(ThemeImageAnchorMode.Calendar, layer.AnchorMode);
            Assert.Equal(2.35d, layer.AnchorDay, 3);
            Assert.Equal(780d, layer.AnchorMinutes, 3);
            Assert.DoesNotContain("schedule", await File.ReadAllTextAsync(package), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CleanupKeepsAssetsReferencedByAnyLiveThemeAndRemovesOnlyOrphans()
    {
        var root = Path.Combine(Path.GetTempPath(), $"iuh-theme-assets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var first = Path.Combine(root, "first.png");
            var second = Path.Combine(root, "second.png");
            var orphan = Path.Combine(root, "orphan.png");
            File.WriteAllBytes(first, [1]);
            File.WriteAllBytes(second, [2]);
            File.WriteAllBytes(orphan, [3]);
            var themeA = UiThemeDefinition.Default with
            {
                BackgroundKind = ThemeBackgroundKind.Image,
                BackgroundValue = first
            };
            var themeB = UiThemeDefinition.Default with
            {
                Layers = [new ThemeImageLayer { Name = "two", AssetPath = second }]
            };

            var removed = ThemeAssetReferenceService.CleanupUnusedAssets(root, themeA, themeB);

            Assert.Equal(1, removed);
            Assert.True(File.Exists(first));
            Assert.True(File.Exists(second));
            Assert.False(File.Exists(orphan));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PackageExportRejectsMissingReferencedAsset()
    {
        var root = Path.Combine(Path.GetTempPath(), $"iuh-theme-missing-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var theme = UiThemeDefinition.Default with
            {
                BackgroundKind = ThemeBackgroundKind.Image,
                BackgroundValue = Path.Combine(root, "missing.png")
            };

            await Assert.ThrowsAsync<FileNotFoundException>(() =>
                ThemePackageService.ExportAsync(theme, Path.Combine(root, "theme.iuhtheme")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PackageImportRejectsTraversalAndCleansTemporaryImport()
    {
        var root = Path.Combine(Path.GetTempPath(), $"iuh-theme-traversal-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var package = Path.Combine(root, "bad.iuhtheme");
        var destination = Path.Combine(root, "imports");
        try
        {
            await using (var stream = File.Create(package))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                var manifest = archive.CreateEntry("theme.json");
                await using (var writer = new StreamWriter(manifest.Open(), Encoding.UTF8))
                {
                    await writer.WriteAsync("{\"BackgroundKind\":3,\"BackgroundValue\":\"assets/../../escape.png\",\"Layers\":[]}");
                }

                var traversal = archive.CreateEntry("assets/../../escape.png");
                await using var asset = traversal.Open();
                await asset.WriteAsync(new byte[] { 1, 2, 3 });
            }

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                ThemePackageService.ImportAsync(package, destination));
            Assert.False(File.Exists(Path.Combine(root, "escape.png")));
            Assert.True(Directory.Exists(destination));
            Assert.Empty(Directory.EnumerateDirectories(destination));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PackageImportRejectsUnexpectedEntries()
    {
        var root = Path.Combine(Path.GetTempPath(), $"iuh-theme-entry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var package = Path.Combine(root, "bad.iuhtheme");
        try
        {
            await using (var stream = File.Create(package))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                var manifest = archive.CreateEntry("theme.json");
                await using (var writer = new StreamWriter(manifest.Open(), Encoding.UTF8))
                {
                    await writer.WriteAsync("{}");
                }

                await using var extra = archive.CreateEntry("data.txt").Open();
                await extra.WriteAsync(new byte[] { 1 });
            }

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                ThemePackageService.ImportAsync(package, Path.Combine(root, "imports")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
