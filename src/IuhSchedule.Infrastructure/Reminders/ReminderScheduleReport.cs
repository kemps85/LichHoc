namespace IuhSchedule.Infrastructure.Reminders;

public sealed record ReminderScheduleReport(
    int ScheduledCount,
    int SkippedCount,
    IReadOnlyList<string> Errors)
{
    public bool Success => Errors.Count == 0;
}
