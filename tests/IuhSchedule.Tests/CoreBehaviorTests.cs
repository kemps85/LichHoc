using IuhSchedule.Core.Changes;
using IuhSchedule.Core.Importing;
using IuhSchedule.Core.Models;
using IuhSchedule.Core.Persistence;
using IuhSchedule.Core.Scheduling;

namespace IuhSchedule.Tests;

public sealed class CoreBehaviorTests
{
    [Theory]
    [InlineData(1, 1, "06:30", "07:20")]
    [InlineData(4, 6, "09:10", "11:40")]
    [InlineData(7, 9, "12:30", "15:00")]
    [InlineData(13, 16, "18:00", "21:30")]
    public void IuhPeriodsMapToApprovedTimes(int first, int last, string expectedStart, string expectedEnd)
    {
        Assert.True(IuhTimeSlots.TryGetRange(first, last, out var start, out var end));
        Assert.Equal(expectedStart, start.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(expectedEnd, end.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void DiffReportsRoomChangeWithoutTouchingManualEvent()
    {
        var start = new DateTimeOffset(2026, 8, 24, 9, 10, 0, TimeSpan.FromHours(7));
        var existing = Event(start, "B3.09", ScheduleSourceKind.Pdf);
        var incoming = existing with { Id = Guid.NewGuid(), Room = "C2.02" };
        var manual = Event(start.AddDays(1), "Tự nhập", ScheduleSourceKind.Manual);

        var changes = ScheduleDiffService.Compare([existing], [incoming]);

        var modified = Assert.Single(changes);
        Assert.Equal(ScheduleChangeKind.Modified, modified.Kind);
        Assert.Contains("Phòng", modified.ChangedFields);
        Assert.Equal(ScheduleSourceKind.Manual, manual.SourceKind);
    }

    [Fact]
    public void DiffAllowsTwoDifferentTimesOnSameCourseDay()
    {
        var start = new DateTimeOffset(2026, 8, 24, 9, 10, 0, TimeSpan.FromHours(7));
        var morning = Event(start, "A1", ScheduleSourceKind.Pdf);
        var afternoon = Event(start.AddHours(3), "A2", ScheduleSourceKind.Pdf);

        var changes = ScheduleDiffService.Compare([], [morning, afternoon]);

        Assert.Equal(2, changes.Count(change => change.Kind == ScheduleChangeKind.Added));
        Assert.DoesNotContain(changes, change => change.Kind == ScheduleChangeKind.Conflict);
    }

    [Fact]
    public void DiffKeepsDifferentGroupsAtTheSameExamSlotAsSeparateEvents()
    {
        var start = new DateTimeOffset(2026, 9, 27, 10, 0, 0, TimeSpan.FromHours(7));
        var groupA = Event(start, "X12.03", ScheduleSourceKind.Pdf) with
        {
            Type = ScheduleEventType.Exam,
            Group = "X12.03"
        };
        var groupB = groupA with
        {
            Id = Guid.NewGuid(),
            Room = "X12.04",
            Group = "X12.04"
        };

        var changes = ScheduleDiffService.Compare([], [groupA, groupB]);

        Assert.Equal(2, changes.Count(change => change.Kind == ScheduleChangeKind.Added));
        Assert.DoesNotContain(changes, change => change.Kind == ScheduleChangeKind.Conflict);
    }

    [Fact]
    public void DiffRecognizesSingleSessionTimeChange()
    {
        var start = new DateTimeOffset(2026, 8, 24, 9, 10, 0, TimeSpan.FromHours(7));
        var existing = Event(start, "A1", ScheduleSourceKind.Pdf);
        var moved = existing with { Id = Guid.NewGuid(), Start = start.AddMinutes(50), End = existing.End.AddMinutes(50) };

        var change = Assert.Single(ScheduleDiffService.Compare([existing], [moved]));

        Assert.Equal(ScheduleChangeKind.Modified, change.Kind);
        Assert.Contains("Thời gian", change.ChangedFields);
    }

    [Fact]
    public void WeeklyRepeatIncludesStartAndStopsAtSelectedDate()
    {
        var dates = WeeklyDateSeries.Expand(new DateOnly(2026, 8, 24), new DateOnly(2026, 9, 14));

        Assert.Equal(
            [
                new DateOnly(2026, 8, 24),
                new DateOnly(2026, 8, 31),
                new DateOnly(2026, 9, 7),
                new DateOnly(2026, 9, 14)
            ],
            dates);
    }

    [Fact]
    public void ImportPreviewRequiresWarningAcknowledgementAndBlocksErrors()
    {
        var scheduleEvent = Event(
            new DateTimeOffset(2026, 8, 24, 9, 10, 0, TimeSpan.FromHours(7)),
            "A1",
            ScheduleSourceKind.Pdf);
        var warningPreview = new ImportPreview(
            new ImportResult(
                "test-parser",
                "warning-hash",
                [scheduleEvent],
                [new ImportIssue(ImportIssueSeverity.Warning, "ROW_REVIEW", "Cần kiểm tra hàng")],
                TimeSpan.Zero),
            [],
            false);
        var errorPreview = warningPreview with
        {
            Import = warningPreview.Import with
            {
                Issues = [new ImportIssue(ImportIssueSeverity.Error, "BAD_PDF", "PDF lỗi")]
            }
        };

        Assert.True(warningPreview.CanApply);
        Assert.True(warningPreview.RequiresWarningAcknowledgement);
        Assert.False(errorPreview.CanApply);
        Assert.False(errorPreview.RequiresWarningAcknowledgement);

        var conflictPreview = warningPreview with
        {
            Changes =
            [
                new ScheduleChange(
                    ScheduleChangeKind.Conflict,
                    scheduleEvent,
                    scheduleEvent with { Id = Guid.NewGuid() },
                    ["Có nhiều buổi trùng slot"])
            ]
        };
        Assert.True(conflictPreview.HasBlockingIssues);
        Assert.False(conflictPreview.CanApply);
    }

    private static ScheduleEvent Event(DateTimeOffset start, string room, ScheduleSourceKind source) => new()
    {
        CourseName = "Môn thử nghiệm",
        CourseCode = "TEST01",
        Start = start,
        End = start.AddMinutes(150),
        Room = room,
        SourceKind = source
    };
}
