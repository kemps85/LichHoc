using IuhSchedule.Core.Models;
using IuhSchedule.Core.Scheduling;

namespace IuhSchedule.Core.Importing;

public sealed record ParsedScheduleEntry
{
    public required string CourseName { get; init; }
    public string CourseCode { get; init; } = string.Empty;
    public string ClassCode { get; init; } = string.Empty;
    public ScheduleEventType Type { get; init; }
    public string Room { get; init; } = string.Empty;
    public string Lecturer { get; init; } = string.Empty;
    public string Group { get; init; } = string.Empty;
    public DateOnly StartDate { get; init; }
    public DateOnly EndDate { get; init; }
    public DayOfWeek? DayOfWeek { get; init; }
    public int FirstPeriod { get; init; }
    public int LastPeriod { get; init; }
    public int SourcePage { get; init; }
    public string SourceEntryKey { get; init; } = string.Empty;
    public double Confidence { get; init; } = 1d;

    public IEnumerable<ScheduleEvent> Expand(string documentHash, TimeZoneInfo? timeZone = null)
    {
        if (StartDate == default || EndDate == default || EndDate < StartDate)
        {
            yield break;
        }

        for (var date = StartDate; ; date = date.AddDays(1))
        {
            if (DayOfWeek is not null && date.DayOfWeek != DayOfWeek)
            {
                continue;
            }

            var range = IuhTimeSlots.ToDateTimeRange(date, FirstPeriod, LastPeriod, timeZone);
            yield return new ScheduleEvent
            {
                CourseName = CourseName,
                CourseCode = CourseCode,
                ClassCode = ClassCode,
                Start = range.Start,
                End = range.End,
                Type = Type,
                Room = Room,
                Lecturer = Lecturer,
                Group = Group,
                SourceKind = ScheduleSourceKind.Pdf,
                SourceDocumentHash = documentHash,
                SourceEntryKey = SourceEntryKey,
                SourcePage = SourcePage,
                Confidence = Confidence
            };

            if (date == EndDate)
            {
                yield break;
            }
        }
    }
}
