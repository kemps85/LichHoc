using IuhSchedule.Infrastructure.Reminders;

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
    }
}
