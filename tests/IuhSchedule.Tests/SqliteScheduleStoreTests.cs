using IuhSchedule.Core.Changes;
using IuhSchedule.Core.Importing;
using IuhSchedule.Core.Models;
using IuhSchedule.Core.Themes;
using IuhSchedule.Infrastructure.Persistence;

namespace IuhSchedule.Tests;

public sealed class SqliteScheduleStoreTests
{
    [Fact]
    public async Task ImportVersionsPreserveManualEventsAndUndo()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"iuh-schedule-test-{Guid.NewGuid():N}");
        var database = Path.Combine(directory, "test.db");
        try
        {
            var store = new SqliteScheduleStore(database);
            await store.InitializeAsync();
            var first = PdfEvent("B3.09", new DateOnly(2026, 8, 24));
            var firstImport = Result("hash-a", [first]);
            await store.ApplyImportAsync(firstImport, "first.pdf");

            var manual = ManualEvent(new DateOnly(2026, 8, 25));
            await store.SaveUserEventAsync(manual);
            var second = first with { Id = Guid.NewGuid(), Room = "C2.02" };
            var secondImport = Result("hash-b", [second]);
            var preview = await store.PreviewImportAsync(secondImport);
            await store.ApplyImportAsync(secondImport, "second.pdf");

            Assert.False(preview.IsSameDocument);
            Assert.Single(preview.Changes, change => change.Kind == ScheduleChangeKind.Modified);
            var afterUpdate = await store.GetEventsAsync();
            Assert.Contains(afterUpdate, item => item.Room == "C2.02");
            Assert.Contains(afterUpdate, item => item.Id == manual.Id);

            Assert.True(await store.UndoLastImportAsync());
            var afterUndo = await store.GetEventsAsync();
            Assert.Contains(afterUndo, item => item.Room == "B3.09");
            Assert.Contains(afterUndo, item => item.Id == manual.Id);
            Assert.False(await store.UndoLastImportAsync());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DeleteImportedEventCreatesLocalTombstoneAndThemeIsSeparate()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"iuh-schedule-test-{Guid.NewGuid():N}");
        var database = Path.Combine(directory, "test.db");
        try
        {
            var store = new SqliteScheduleStore(database);
            await store.InitializeAsync();
            var imported = PdfEvent("B3.09", new DateOnly(2026, 8, 24));
            await store.ApplyImportAsync(Result("hash-a", [imported]), "first.pdf");
            await store.DeleteEventAsync(imported);
            await store.SaveThemeAsync(new UiThemeDefinition
            {
                Name = "Tự chọn",
                AccentColor = "#FF4F9A",
                SidebarMode = SidebarMode.IconOnly
            });

            Assert.Empty(await store.GetEventsAsync());
            var theme = await store.GetThemeAsync();
            Assert.Equal("Tự chọn", theme.Name);
            Assert.Equal(SidebarMode.IconOnly, theme.SidebarMode);
            Assert.Single(await store.GetImportHistoryAsync());

            await store.SaveThemeAsync(UiThemeDefinition.Default);
            var restored = await store.GetThemeAsync();
            Assert.Equal(UiThemeDefinition.Default.Name, restored.Name);
            Assert.Equal(UiThemeDefinition.Default.BackgroundKind, restored.BackgroundKind);
            Assert.Equal(UiThemeDefinition.Default.BackgroundValue, restored.BackgroundValue);
            Assert.Equal(UiThemeDefinition.Default.SecondaryBackgroundValue, restored.SecondaryBackgroundValue);
            Assert.Equal(UiThemeDefinition.Default.AccentColor, restored.AccentColor);
            Assert.Equal(UiThemeDefinition.Default.SurfaceOpacity, restored.SurfaceOpacity);
            Assert.Equal(UiThemeDefinition.Default.SidebarMode, restored.SidebarMode);
            Assert.Empty(restored.Layers);
            Assert.Empty(await store.GetEventsAsync());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SavedThemeLayersCanBeEditedAndDeletedWithoutChangingEvents()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"iuh-schedule-test-{Guid.NewGuid():N}");
        var database = Path.Combine(directory, "test.db");
        try
        {
            var store = new SqliteScheduleStore(database);
            await store.InitializeAsync();
            var imported = PdfEvent("B3.09", new DateOnly(2026, 8, 24));
            await store.ApplyImportAsync(Result("hash-a", [imported]), "first.pdf");

            var first = new ThemeImageLayer
            {
                Name = "Sticker một",
                AssetPath = Path.Combine(directory, "one.png"),
                AnchorMode = ThemeImageAnchorMode.Calendar,
                AnchorDay = 1.25d,
                AnchorMinutes = 780d,
                X = 0.2d,
                Y = 0.3d
            };
            var second = new ThemeImageLayer
            {
                Name = "Sticker hai",
                AssetPath = Path.Combine(directory, "two.png"),
                AnchorMode = ThemeImageAnchorMode.Workspace,
                X = 0.6d,
                Y = 0.4d
            };
            await store.SaveThemeAsync(UiThemeDefinition.Default with { Layers = [first, second] });

            var loaded = await store.GetThemeAsync();
            var editedFirst = first with { X = 0.42d, Rotation = 30d, Opacity = 0.7d };
            await store.SaveThemeAsync(loaded with
            {
                Layers = [editedFirst, second]
            });

            var edited = await store.GetThemeAsync();
            var restoredFirst = Assert.Single(edited.Layers, item => item.Id == first.Id);
            Assert.Equal(0.42d, restoredFirst.X, 3);
            Assert.Equal(30d, restoredFirst.Rotation, 3);
            Assert.Equal(0.7d, restoredFirst.Opacity, 3);
            Assert.Equal(ThemeImageAnchorMode.Calendar, restoredFirst.AnchorMode);
            Assert.Equal(1.25d, restoredFirst.AnchorDay, 3);
            Assert.Equal(780d, restoredFirst.AnchorMinutes, 3);

            await store.SaveThemeAsync(edited with
            {
                Layers = edited.Layers.Where(item => item.Id != first.Id).ToArray()
            });

            var afterDelete = await store.GetThemeAsync();
            Assert.DoesNotContain(afterDelete.Layers, item => item.Id == first.Id);
            Assert.Contains(afterDelete.Layers, item => item.Id == second.Id);
            Assert.Single(await store.GetEventsAsync(), item => item.Id == imported.Id);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DeletingEditedPdfEventKeepsOriginalHidden()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"iuh-schedule-test-{Guid.NewGuid():N}");
        var database = Path.Combine(directory, "test.db");
        try
        {
            var store = new SqliteScheduleStore(database);
            await store.InitializeAsync();
            var imported = PdfEvent("B3.09", new DateOnly(2026, 8, 24));
            await store.ApplyImportAsync(Result("hash-a", [imported]), "first.pdf");

            var edited = imported with
            {
                Room = "C2.02",
                SourceKind = ScheduleSourceKind.UserOverride,
                IsUserModified = true,
                OverridesMatchKey = imported.MatchKey
            };
            await store.SaveUserEventAsync(edited);
            Assert.Single(await store.GetEventsAsync(), item => item.Room == "C2.02");

            await store.DeleteEventAsync(edited);

            Assert.Empty(await store.GetEventsAsync());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ManualEventCanBeCreatedUpdatedAndDeleted()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"iuh-schedule-test-{Guid.NewGuid():N}");
        var database = Path.Combine(directory, "test.db");
        try
        {
            var store = new SqliteScheduleStore(database);
            await store.InitializeAsync();
            var manual = ManualEvent(new DateOnly(2026, 8, 25));

            await store.SaveUserEventAsync(manual);
            Assert.Single(await store.GetEventsAsync(), item => item.Id == manual.Id);

            var edited = manual with { Room = "V11.01", Notes = "Đã đổi phòng" };
            await store.SaveUserEventAsync(edited);
            var saved = Assert.Single(await store.GetEventsAsync());
            Assert.Equal("V11.01", saved.Room);
            Assert.Equal("Đã đổi phòng", saved.Notes);

            await store.DeleteEventAsync(saved);
            Assert.Empty(await store.GetEventsAsync());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static ImportResult Result(string hash, IReadOnlyList<ScheduleEvent> events) =>
        new("test-parser", hash, events, [], TimeSpan.FromMilliseconds(10));

    private static ScheduleEvent PdfEvent(string room, DateOnly date)
    {
        var start = new DateTimeOffset(date.Year, date.Month, date.Day, 9, 10, 0, TimeSpan.FromHours(7));
        return new ScheduleEvent
        {
            CourseName = "Môn PDF",
            CourseCode = "PDF01",
            Start = start,
            End = start.AddMinutes(150),
            Room = room,
            SourceKind = ScheduleSourceKind.Pdf
        };
    }

    private static ScheduleEvent ManualEvent(DateOnly date)
    {
        var start = new DateTimeOffset(date.Year, date.Month, date.Day, 12, 30, 0, TimeSpan.FromHours(7));
        return new ScheduleEvent
        {
            CourseName = "Môn nhập tay",
            Start = start,
            End = start.AddMinutes(150),
            SourceKind = ScheduleSourceKind.Manual
        };
    }
}
