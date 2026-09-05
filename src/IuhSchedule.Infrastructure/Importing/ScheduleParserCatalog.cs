using IuhSchedule.Core.Importing;

namespace IuhSchedule.Infrastructure.Importing;

/// <summary>
/// Single source of truth for the parser set used by the desktop app and CLI.
/// Keeping registration here prevents the two hosts from silently drifting.
/// </summary>
public static class ScheduleParserCatalog
{
    public static IReadOnlyList<IScheduleDocumentParser> CreateDefault() =>
        [new CreditSchedulePdfParser(), new StudentSchedulePdfParser()];
}
