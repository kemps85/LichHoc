using IuhSchedule.Core.Models;

namespace IuhSchedule.Infrastructure.Reminders;

public sealed record ReminderTaskPlan(
    Guid EventId,
    string TaskName,
    DateTimeOffset Trigger,
    TimeSpan Offset,
    string CourseName);

public sealed record ReminderPlan(
    IReadOnlyList<ReminderTaskPlan> Tasks,
    int SkippedCount,
    IReadOnlyList<string>? Errors = null);

/// <summary>
/// Builds the desired reminder state without touching Windows Task Scheduler.
/// Keeping this calculation pure makes horizon/offset behavior testable on any OS.
/// </summary>
public static class ReminderPlanner
{
    public static ReminderPlan Build(
        IEnumerable<ScheduleEvent> events,
        DateTimeOffset now,
        DateTimeOffset horizon,
        string taskFolder = ReminderTaskNamespace.DefaultTaskFolder)
    {
        ArgumentNullException.ThrowIfNull(events);
        taskFolder = ReminderTaskNamespace.NormalizeFolder(taskFolder);
        if (horizon <= now) throw new ArgumentException("Mốc kết thúc reminder phải sau thời điểm hiện tại.", nameof(horizon));

        var tasks = new List<ReminderTaskPlan>();
        var skipped = 0;
        var errors = new List<string>();
        foreach (var scheduleEvent in events.Where(item => !item.IsDeleted).OrderBy(item => item.Start))
        {
            try
            {
                scheduleEvent.Validate(validateReminderOffsets: false);
            }
            catch (InvalidOperationException exception)
            {
                errors.Add($"{scheduleEvent.Id:D}: {exception.Message}");
                skipped++;
                continue;
            }

            foreach (var offset in (scheduleEvent.ReminderOffsets ?? []).Distinct().OrderBy(item => item))
            {
                if (offset <= TimeSpan.Zero)
                {
                    skipped++;
                    continue;
                }

                DateTimeOffset trigger;
                try
                {
                    trigger = scheduleEvent.Start - offset;
                }
                catch (ArgumentOutOfRangeException)
                {
                    errors.Add($"{scheduleEvent.Id:D}: khoảng reminder làm tràn mốc thời gian.");
                    skipped++;
                    continue;
                }

                if (trigger <= now.AddSeconds(20) || trigger > horizon)
                {
                    skipped++;
                    continue;
                }

                tasks.Add(new ReminderTaskPlan(
                    scheduleEvent.Id,
                    $"{taskFolder}{scheduleEvent.Id:N}-{BuildOffsetToken(offset)}",
                    trigger,
                    offset,
                    scheduleEvent.CourseName));
            }
        }

        return new ReminderPlan(tasks, skipped, errors);
    }

    private static string BuildOffsetToken(TimeSpan offset) =>
        offset.Ticks % TimeSpan.TicksPerMinute == 0
            && offset.TotalMinutes <= int.MaxValue
            ? ((long)offset.TotalMinutes).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : $"t{offset.Ticks}";
}
