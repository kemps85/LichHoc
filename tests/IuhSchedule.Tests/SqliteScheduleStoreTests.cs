using System.Security.Cryptography;
using IuhSchedule.Core.Changes;
using IuhSchedule.Core.Importing;
using IuhSchedule.Core.Models;
using IuhSchedule.Core.Persistence;
using IuhSchedule.Core.Themes;
using IuhSchedule.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace IuhSchedule.Tests;

public sealed class SqliteScheduleStoreTests
{
    [Fact]
    public void InstanceMutexNameIsStablePerDataRoot()
    {
        var first = AppStoragePaths.GetInstanceMutexName(@"C:\Users\test\Data");
        var same = AppStoragePaths.GetInstanceMutexName(@"C:\Users\test\Data");
        var other = AppStoragePaths.GetInstanceMutexName(@"C:\Users\other\Data");

        Assert.Equal(first, same);
        Assert.NotEqual(first, other);
        Assert.StartsWith("Global\\IUHSchedule-", first, StringComparison.Ordinal);
    }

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
    public async Task EditedPdfEventFollowsStableReconciliationIdentityAcrossReimport()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"iuh-schedule-test-{Guid.NewGuid():N}");
        var database = Path.Combine(directory, "test.db");
        try
        {
            var store = new SqliteScheduleStore(database);
            await store.InitializeAsync();
            var imported = PdfEvent("B3.09", new DateOnly(2026, 8, 24)) with
            {
                ClassCode = "X12.03",
                Group = "1"
            };
            await store.ApplyImportAsync(Result("hash-a", [imported]), "first.pdf");

            await store.SaveUserEventAsync(imported with
            {
                Room = "C2.02",
                SourceKind = ScheduleSourceKind.UserOverride,
                IsUserModified = true,
                OverridesMatchKey = imported.MatchKey,
                OverridesReconciliationKey = imported.ReconciliationKey
            });

            var reimported = imported with { Id = Guid.NewGuid(), Room = "D1.01" };
            await store.ApplyImportAsync(Result("hash-b", [reimported]), "second.pdf");

            var effective = await store.GetEventsAsync();
            var overridden = Assert.Single(effective, item => item.ReconciliationKey == imported.ReconciliationKey);
            Assert.Equal("C2.02", overridden.Room);
            Assert.DoesNotContain(effective, item => item.Room == "D1.01");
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
    public async Task ReimportWithChangedTimeKeepsOrphanedOverrideAndShowsIncomingRow()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"iuh-schedule-test-{Guid.NewGuid():N}");
        var database = Path.Combine(directory, "test.db");
        try
        {
            var store = new SqliteScheduleStore(database);
            await store.InitializeAsync();
            var imported = PdfEvent("B3.09", new DateOnly(2026, 8, 24));
            await store.ApplyImportAsync(Result("hash-a", [imported]), "first.pdf");
            await store.SaveUserEventAsync(imported with
            {
                Room = "C2.02",
                SourceKind = ScheduleSourceKind.UserOverride,
                IsUserModified = true,
                OverridesMatchKey = imported.MatchKey,
                OverridesReconciliationKey = imported.ReconciliationKey
            });

            var moved = imported with
            {
                Id = Guid.NewGuid(),
                Start = imported.Start.AddDays(1),
                End = imported.End.AddDays(1),
                Room = "D1.01"
            };
            await store.ApplyImportAsync(Result("hash-b", [moved]), "second.pdf");

            var effective = await store.GetEventsAsync();
            Assert.Contains(effective, item => item.Room == "C2.02" && item.IsUserModified);
            Assert.Contains(effective, item => item.Room == "D1.01" && item.SourceKind == ScheduleSourceKind.Pdf);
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
    public async Task OverrideIdentityKeepsSiblingClassAndGroupVisible()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"iuh-schedule-test-{Guid.NewGuid():N}");
        var database = Path.Combine(directory, "test.db");
        try
        {
            var store = new SqliteScheduleStore(database);
            await store.InitializeAsync();
            var first = PdfEvent("X12.03", new DateOnly(2026, 8, 24)) with { ClassCode = "L01", Group = "A" };
            var sibling = first with { Id = Guid.NewGuid(), ClassCode = "L02", Group = "B", Room = "X12.04" };
            await store.ApplyImportAsync(Result("hash-a", [first, sibling]), "first.pdf");

            await store.DeleteEventAsync(first);
            var afterDelete = await store.GetEventsAsync();
            Assert.DoesNotContain(afterDelete, item => item.ReconciliationKey == first.ReconciliationKey);
            Assert.Contains(afterDelete, item => item.ReconciliationKey == sibling.ReconciliationKey);

            var changedFirst = first with { Id = Guid.NewGuid(), Room = "D1.01" };
            var changedSibling = sibling with { Id = Guid.NewGuid(), Room = "D1.02" };
            await store.ApplyImportAsync(Result("hash-b", [changedFirst, changedSibling]), "second.pdf");
            var afterReimport = await store.GetEventsAsync();
            Assert.DoesNotContain(afterReimport, item => item.ReconciliationKey == first.ReconciliationKey && item.SourceKind == ScheduleSourceKind.Pdf);
            Assert.Contains(afterReimport, item => item.ReconciliationKey == sibling.ReconciliationKey && item.Room == "D1.02");
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task PreviewUsesEmptyBaselineAndRejectsRevisionAndAbaChanges()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"iuh-schedule-test-{Guid.NewGuid():N}");
        var database = Path.Combine(directory, "test.db");
        try
        {
            var store = new SqliteScheduleStore(database);
            await store.InitializeAsync();
            var first = PdfEvent("A", new DateOnly(2026, 8, 24));
            var emptyPreview = await store.PreviewImportAsync(Result("hash-a", [first]));
            Assert.Null(emptyPreview.ActiveDocumentHash);
            Assert.Equal(0, emptyPreview.BaseRevision);
            await store.ApplyImportAsync(Result("hash-a", [first]), "first.pdf", emptyPreview, warningsAcknowledged: false);

            var secondImport = Result("hash-b", [first with { Id = Guid.NewGuid(), Room = "B" }]);
            var nextPreview = await store.PreviewImportAsync(secondImport);
            await store.ApplyImportAsync(secondImport, "second.pdf", nextPreview, warningsAcknowledged: false);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.ApplyImportAsync(Result("hash-a", [first]), "old-preview.pdf", emptyPreview, warningsAcknowledged: false));

            Assert.True(await store.UndoLastImportAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.ApplyImportAsync(secondImport, "aba.pdf", nextPreview, warningsAcknowledged: false));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task PreviewSeparatesRawPdfDiffFromEffectiveUserOverrideResult()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"iuh-schedule-test-{Guid.NewGuid():N}");
        var database = Path.Combine(directory, "test.db");
        try
        {
            var store = new SqliteScheduleStore(database);
            await store.InitializeAsync();
            var imported = PdfEvent("A", new DateOnly(2026, 8, 24));
            await store.ApplyImportAsync(Result("hash-a", [imported]), "first.pdf");
            await store.SaveUserEventAsync(imported with { Room = "Override room" });

            var incoming = Result("hash-b", [imported with { Id = Guid.NewGuid(), Room = "Incoming room" }]);
            var preview = await store.PreviewImportAsync(incoming);

            Assert.Contains(preview.Changes, change => change.Kind == ScheduleChangeKind.Modified && change.ChangedFields.Contains("Phòng"));
            Assert.DoesNotContain(preview.EffectiveChanges, change => change.Kind == ScheduleChangeKind.Modified && change.ChangedFields.Contains("Phòng"));
            Assert.Equal(incoming.EventFingerprint, preview.ImportEventFingerprint);

            var mutated = incoming with { Events = [] };
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ApplyImportAsync(mutated, "mutated.pdf", preview, warningsAcknowledged: false));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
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

    [Fact]
    public async Task ApplyImportRejectsUnsafeResultsDuplicateDocumentsAndStalePreviews()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"iuh-schedule-test-{Guid.NewGuid():N}");
        var database = Path.Combine(directory, "test.db");
        try
        {
            var store = new SqliteScheduleStore(database);
            await store.InitializeAsync();
            var imported = PdfEvent("B3.09", new DateOnly(2026, 8, 24));

            var empty = new ImportResult(
                "unsupported",
                "empty-hash",
                [],
                [new ImportIssue(ImportIssueSeverity.Error, "PDF_LAYOUT_UNKNOWN", "Không nhận diện được PDF.")],
                TimeSpan.Zero);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ApplyImportAsync(empty, "empty.pdf"));

            await store.ApplyImportAsync(Result("hash-a", [imported]), "first.pdf");

            var warningImport = new ImportResult(
                "test-parser",
                "warning-hash",
                [imported with { Id = Guid.NewGuid(), Room = "C2.02" }],
                [new ImportIssue(ImportIssueSeverity.Warning, "ROW_REVIEW", "Cần kiểm tra hàng")],
                TimeSpan.Zero);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.ApplyImportAsync(warningImport, "warning.pdf"));
            await store.ApplyImportAsync(warningImport, "warning.pdf", expectedActiveDocumentHash: "hash-a", warningsAcknowledged: true);

            var conflict = Result(
                "conflict-hash",
                [
                    imported with { Id = Guid.NewGuid(), Room = "C2.02" },
                    imported with { Id = Guid.NewGuid(), Room = "D1.01" }
                ]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ApplyImportAsync(conflict, "conflict.pdf"));

            var duplicate = imported with { Id = Guid.NewGuid() };
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.ApplyImportAsync(Result("warning-hash", [duplicate]), "duplicate.pdf"));

            var preview = await store.PreviewImportAsync(Result("hash-b", [imported with { Id = Guid.NewGuid(), Room = "C2.02" }]));
            await store.ApplyImportAsync(Result("hash-c", [imported with { Id = Guid.NewGuid(), Room = "D1.01" }]), "third.pdf");

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.ApplyImportAsync(
                    Result("hash-b", [imported with { Id = Guid.NewGuid(), Room = "C2.02" }]),
                    "second.pdf",
                    preview.ActiveDocumentHash));

            var active = Assert.Single(await store.GetImportHistoryAsync(), item => item.IsActive);
            Assert.Equal("hash-c", active.DocumentHash);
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
    public async Task SavingRepeatedEventsIsAtomicWhenOneEventIsInvalid()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"iuh-schedule-test-{Guid.NewGuid():N}");
        var database = Path.Combine(directory, "test.db");
        try
        {
            var store = new SqliteScheduleStore(database);
            await store.InitializeAsync();
            var valid = ManualEvent(new DateOnly(2026, 8, 25));
            var invalid = valid with { Id = Guid.NewGuid(), CourseName = string.Empty };

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.SaveUserEventsAsync([valid, invalid]));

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
    public async Task ReminderSettingsRoundTripAndClampHorizon()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"iuh-schedule-test-{Guid.NewGuid():N}");
        var database = Path.Combine(directory, "test.db");
        try
        {
            var store = new SqliteScheduleStore(database);
            await store.InitializeAsync();
            Assert.Equal(new ReminderSettings(), await store.GetReminderSettingsAsync());

            await store.SaveReminderSettingsAsync(new ReminderSettings(true, 99999));
            var saved = await store.GetReminderSettingsAsync();
            Assert.True(saved.AutoSyncOnChanges);
            Assert.Equal(3650, saved.HorizonDays);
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
    public async Task CorruptThemeSettingFallsBackToDefaultWithoutBlockingScheduleLoad()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"iuh-schedule-test-{Guid.NewGuid():N}");
        var database = Path.Combine(directory, "test.db");
        try
        {
            var store = new SqliteScheduleStore(database);
            await store.InitializeAsync();
            await using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "INSERT INTO app_settings(setting_key, setting_value) VALUES('active_theme', '{not-json}')";
                await command.ExecuteNonQueryAsync();
                await connection.CloseAsync();
            }

            var theme = await store.GetThemeAsync();
            Assert.Equal(UiThemeDefinition.Default.Name, theme.Name);
            Assert.True(store.ThemeNeedsRecovery);
            Assert.Equal("{not-json}", store.ThemeRecoveryPayload);
            Assert.Empty(await store.GetEventsAsync());
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CorruptEventRowsAreIsolatedAndFutureSchemaIsRejected()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"iuh-schedule-test-{Guid.NewGuid():N}");
        var database = Path.Combine(directory, "test.db");
        try
        {
            var store = new SqliteScheduleStore(database);
            await store.InitializeAsync();
            var valid = ManualEvent(new DateOnly(2026, 8, 25));
            await store.SaveUserEventAsync(valid);
            var futureEventId = Guid.NewGuid().ToString("D");
            await using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "INSERT INTO user_events(event_id, event_json, updated_at) VALUES($id, $json, $time);";
                command.Parameters.AddWithValue("$id", futureEventId);
                command.Parameters.AddWithValue("$json", "{\"PayloadVersion\":999,\"CourseName\":\"future\"}");
                command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
                await command.ExecuteNonQueryAsync();
            }

            await Assert.ThrowsAsync<InvalidDataException>(() => store.GetEventsAsync());
            Assert.Contains(store.LastLoadIssues, issue => issue.Table == "user_events");
            await using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM user_events WHERE event_id = $id;";
                command.Parameters.AddWithValue("$id", futureEventId);
                Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
            }

            await using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "UPDATE app_metadata SET metadata_value = '99' WHERE metadata_key = 'schema_version';";
                await command.ExecuteNonQueryAsync();
            }

            var futureDatabaseHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(database)));
            await Assert.ThrowsAsync<InvalidDataException>(() => new SqliteScheduleStore(database).InitializeAsync());
            Assert.Equal(futureDatabaseHash, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(database))));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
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
