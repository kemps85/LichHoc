using System.Text.Json;

namespace IuhSchedule.Core.Themes;

public enum SidebarMode
{
    Expanded,
    IconOnly,
    Hidden,
    AutoHide
}

public enum ThemeBackgroundKind
{
    None,
    SolidColor,
    Gradient,
    Image
}

public enum ThemeBackgroundFitMode
{
    Cover,
    Fit,
    Stretch,
    Original
}

public enum ThemeImagePlacement
{
    Background,
    BehindInterface,
    AboveInterface
}

public enum ThemeImageAnchorMode
{
    Calendar,
    Workspace
}

public sealed record ThemeImageLayer
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; init; }
    public required string AssetPath { get; init; }
    public ThemeImagePlacement Placement { get; init; }
    public ThemeImageAnchorMode AnchorMode { get; init; } = ThemeImageAnchorMode.Calendar;
    // AnchorDay is the day column plus its fractional offset; AnchorMinutes is local time on the calendar.
    // Negative values mean that an older v2 layer still needs a one-time migration from X/Y.
    public double AnchorDay { get; init; } = -1d;
    public double AnchorMinutes { get; init; } = -1d;
    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; } = 0.25d;
    public double Height { get; init; } = 0.25d;
    public double Rotation { get; init; }
    public double Opacity { get; init; } = 1d;
    public int ZIndex { get; init; }
    public bool IsLocked { get; init; }
    public bool IsVisible { get; init; } = true;
    public bool PreserveAspectRatio { get; init; } = true;
    public double CropLeft { get; init; }
    public double CropTop { get; init; }
    public double CropRight { get; init; }
    public double CropBottom { get; init; }
}

public sealed record UiThemeDefinition
{
    public const int CurrentSchemaVersion = 2;

    public string Name { get; init; } = "Mặc định";
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public ThemeBackgroundKind BackgroundKind { get; init; } = ThemeBackgroundKind.SolidColor;
    public string BackgroundValue { get; init; } = "#F7F8FC";
    public string SecondaryBackgroundValue { get; init; } = "#FFFFFF";
    public double GradientAngle { get; init; } = 35d;
    public ThemeBackgroundFitMode BackgroundFitMode { get; init; } = ThemeBackgroundFitMode.Cover;
    public double BackgroundFocalX { get; init; } = 0.5d;
    public double BackgroundFocalY { get; init; } = 0.5d;
    public double BackgroundBlur { get; init; }
    public double BackgroundBrightness { get; init; } = 1d;
    public string BackgroundOverlayColor { get; init; } = "#FFFFFF";
    public double BackgroundOverlayOpacity { get; init; } = 0.08d;
    public bool UseGlassEffect { get; init; } = true;
    public string AccentColor { get; init; } = "#0B63CE";
    public double AppOpacity { get; init; } = 0.94d;
    public double CalendarOpacity { get; init; } = 0.74d;
    public double CardOpacity { get; init; } = 0.96d;
    public double GridLineOpacity { get; init; } = 0.55d;
    public double CalendarOverlayOpacity { get; init; } = 0.06d;
    public double SidebarOpacity { get; init; } = 0.88d;
    // Giữ trường cũ để theme v1 vẫn đọc được và để export không làm mất dữ liệu cũ.
    public double SurfaceOpacity { get; init; } = 1d;
    public SidebarMode SidebarMode { get; init; } = SidebarMode.Expanded;
    public IReadOnlyList<ThemeImageLayer> Layers { get; init; } = [];

    public static UiThemeDefinition Default { get; } = new()
    {
        Name = "Màu đơn",
        SchemaVersion = CurrentSchemaVersion
    };

    public UiThemeDefinition Normalize()
    {
        var normalized = this with
        {
            SchemaVersion = CurrentSchemaVersion,
            BackgroundFocalX = Math.Clamp(BackgroundFocalX, 0d, 1d),
            BackgroundFocalY = Math.Clamp(BackgroundFocalY, 0d, 1d),
            BackgroundBlur = Math.Clamp(BackgroundBlur, 0d, 30d),
            BackgroundBrightness = Math.Clamp(BackgroundBrightness, 0.45d, 1.55d),
            BackgroundOverlayOpacity = Math.Clamp(BackgroundOverlayOpacity, 0d, 0.8d),
            AppOpacity = Math.Clamp(AppOpacity, 0.45d, 1d),
            CalendarOpacity = Math.Clamp(CalendarOpacity, 0.35d, 1d),
            CardOpacity = Math.Clamp(CardOpacity, 0.45d, 1d),
            GridLineOpacity = Math.Clamp(GridLineOpacity, 0.15d, 1d),
            CalendarOverlayOpacity = Math.Clamp(CalendarOverlayOpacity, 0d, 0.65d),
            SidebarOpacity = Math.Clamp(SidebarOpacity, 0.45d, 1d),
            SurfaceOpacity = Math.Clamp(SurfaceOpacity, 0.45d, 1d),
            Layers = (Layers ?? []).Select(layer => layer with
            {
                AnchorDay = double.IsFinite(layer.AnchorDay) ? Math.Clamp(layer.AnchorDay, -1d, 6.99d) : -1d,
                AnchorMinutes = double.IsFinite(layer.AnchorMinutes) ? Math.Clamp(layer.AnchorMinutes, -1d, 1440d) : -1d
            }).ToArray()
        };

        if (SchemaVersion >= CurrentSchemaVersion)
        {
            return normalized;
        }

        var legacyOpacity = Math.Clamp(SurfaceOpacity, 0.45d, 1d);
        return normalized with
        {
            AppOpacity = legacyOpacity,
            CalendarOpacity = Math.Clamp(legacyOpacity * 0.84d, 0.35d, 1d),
            SidebarOpacity = legacyOpacity,
            CardOpacity = Math.Clamp(legacyOpacity + 0.04d, 0.45d, 1d),
            SchemaVersion = CurrentSchemaVersion,
            SurfaceOpacity = legacyOpacity
        };
    }

    public static UiThemeDefinition FromJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        var theme = JsonSerializer.Deserialize<UiThemeDefinition>(json)
                    ?? throw new InvalidDataException("Theme không hợp lệ.");
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty(nameof(SchemaVersion), out _)
            ? theme.Normalize()
            : (theme with { SchemaVersion = 1 }).Normalize();
    }
}
