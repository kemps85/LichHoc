using IuhSchedule.Infrastructure.Reminders;
using IuhSchedule.Core.Models;

namespace IuhSchedule.Tests;

public sealed class WindowsReminderSchedulerTests
{
    [Fact]
    public void TaskXmlUsesExactExecutableArgumentsAndLocalBoundary()
    {
        var trigger = new DateTime(2026, 8, 24, 9, 55, 0, DateTimeKind.Unspecified);
        var xml = WindowsReminderScheduler.BuildTaskXml(
            trigger,
            @"C:\Program Files\IUH Schedule\IuhSchedule.App.exe",
            "--remind 00000000-0000-0000-0000-000000000001",
            "Nhắc lịch Toán & Anh văn");

        Assert.Contains("2026-08-24T09:55:00", xml, StringComparison.Ordinal);
        Assert.Contains(@"C:\Program Files\IUH Schedule\IuhSchedule.App.exe", xml, StringComparison.Ordinal);
        Assert.Contains("--remind 00000000-0000-0000-0000-000000000001", xml, StringComparison.Ordinal);
        Assert.Contains("Toán &amp; Anh văn", xml, StringComparison.Ordinal);
        Assert.Contains("InteractiveToken", xml, StringComparison.Ordinal);
        Assert.Contains("<StartWhenAvailable>true</StartWhenAvailable>", xml, StringComparison.Ordinal);
        Assert.Contains("<WakeToRun>true</WakeToRun>", xml, StringComparison.Ordinal);
        Assert.Contains("<MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void ReminderArgumentsCarryTheExactDataRoot()
    {
        var root = @"C:\Users\Test User\IUH Schedule\Profile";
        var arguments = WindowsReminderScheduler.BuildReminderArguments(
            Guid.Parse("00000000-0000-0000-0000-000000000001"),
            root);

        Assert.Equal(
            "--remind 00000000-0000-0000-0000-000000000001 --data-root \"C:\\USERS\\TEST USER\\IUH SCHEDULE\\PROFILE\"",
            arguments);
    }

    [Fact]
    public void ReminderSyncStateTreatsCorruptStateAsPendingRecovery()
    {
        var root = Path.Combine(Path.GetTempPath(), $"iuh-reminder-state-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "reminder-sync-state.json"), "{not-json}");

            var state = WindowsReminderScheduler.ReadSyncState(root);

            Assert.NotNull(state);
            Assert.True(state!.Pending);
            Assert.Contains(state.Errors, error => error.Contains("hỏng", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ReminderNamespaceIsStablePerDataRootAndRejectsTraversal()
    {
        var first = ReminderTaskNamespace.ForDataRoot(@"C:\Users\test\Data");
        var same = ReminderTaskNamespace.ForDataRoot(@"C:\Users\test\Data");
        var other = ReminderTaskNamespace.ForDataRoot(@"C:\Users\other\Data");

        Assert.Equal(first, same);
        Assert.NotEqual(first, other);
        Assert.StartsWith(ReminderTaskNamespace.RootFolder, first, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("\\", first, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => ReminderTaskNamespace.NormalizeFolder("\\IUH Schedule\\..\\Other\\"));
    }

    [Fact]
    public void TaskXmlUsesProfileFolderWhenProvided()
    {
        var folder = ReminderTaskNamespace.ForDataRoot(@"C:\Users\test\Data");
        var xml = WindowsReminderScheduler.BuildTaskXml(
            new DateTime(2026, 8, 24, 9, 55, 0, DateTimeKind.Unspecified),
            @"C:\Program Files\IUH Schedule\IuhSchedule.App.exe",
            "--remind 00000000-0000-0000-0000-000000000001",
            "Nhắc lịch",
            folder);

        Assert.Contains($"<URI>{folder}</URI>", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void ReminderPlannerBuildsDeterministicDesiredTasksAndSkipsOutsideHorizon()
    {
        var now = new DateTimeOffset(2026, 8, 24, 8, 0, 0, TimeSpan.FromHours(7));
        var first = new ScheduleEvent
        {
            CourseName = "Môn A",
            Start = now.AddHours(2),
            End = now.AddHours(3),
            Id = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            ReminderOffsets = [TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30)]
        };
        var deleted = first with { Id = Guid.NewGuid(), IsDeleted = true };
        var tooFar = first with { Id = Guid.NewGuid(), Start = now.AddDays(5), End = now.AddDays(5).AddHours(1) };

        var plan = ReminderPlanner.Build([tooFar, deleted, first], now, now.AddDays(1));

        Assert.Equal(2, plan.Tasks.Count);
        Assert.Equal(2, plan.SkippedCount);
        Assert.Equal($"{ReminderTaskNamespace.DefaultTaskFolder}{first.Id:N}-15", plan.Tasks[0].TaskName);
        Assert.Equal($"{ReminderTaskNamespace.DefaultTaskFolder}{first.Id:N}-30", plan.Tasks[1].TaskName);
        Assert.True(plan.Tasks[0].Trigger > plan.Tasks[1].Trigger);
    }

    [Fact]
    public void ReminderPlannerSkipsNonPositiveOffsets()
    {
        var now = new DateTimeOffset(2026, 8, 24, 8, 0, 0, TimeSpan.FromHours(7));
        var item = new ScheduleEvent
        {
            CourseName = "Môn A",
            Start = now.AddHours(2),
            End = now.AddHours(3),
            ReminderOffsets = [TimeSpan.Zero, TimeSpan.FromMinutes(-5), TimeSpan.FromMinutes(15)]
        };

        var plan = ReminderPlanner.Build([item], now, now.AddDays(1));

        Assert.Single(plan.Tasks);
        Assert.Equal(2, plan.SkippedCount);
    }
}
