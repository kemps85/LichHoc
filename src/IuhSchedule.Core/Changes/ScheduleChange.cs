using IuhSchedule.Core.Models;

namespace IuhSchedule.Core.Changes;

public enum ScheduleChangeKind
{
    Added,
    Modified,
    Removed,
    Unchanged,
    Conflict
}

public sealed record ScheduleChange(
    ScheduleChangeKind Kind,
    ScheduleEvent? Current,
    ScheduleEvent? Incoming,
    IReadOnlyList<string> ChangedFields);

