using IuhSchedule.Core.Themes;
using IuhSchedule.Infrastructure.Themes;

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
}
