namespace IuhSchedule.Core.Scheduling;

public static class IuhTimeSlots
{
    private static readonly Dictionary<int, (TimeOnly Start, TimeOnly End)> Slots =
        new()
        {
            [1] = (new(6, 30), new(7, 20)),
            [2] = (new(7, 20), new(8, 10)),
            [3] = (new(8, 10), new(9, 0)),
            [4] = (new(9, 10), new(10, 0)),
            [5] = (new(10, 0), new(10, 50)),
            [6] = (new(10, 50), new(11, 40)),
            [7] = (new(12, 30), new(13, 20)),
            [8] = (new(13, 20), new(14, 10)),
            [9] = (new(14, 10), new(15, 0)),
            [10] = (new(15, 10), new(16, 0)),
            [11] = (new(16, 0), new(16, 50)),
            [12] = (new(16, 50), new(17, 40)),
            [13] = (new(18, 0), new(18, 50)),
            [14] = (new(18, 50), new(19, 40)),
            [15] = (new(19, 50), new(20, 40)),
            [16] = (new(20, 40), new(21, 30))
        };

    public static bool TryGetRange(int firstPeriod, int lastPeriod, out TimeOnly start, out TimeOnly end)
    {
        start = default;
        end = default;
        if (firstPeriod > lastPeriod || !Slots.TryGetValue(firstPeriod, out var first) || !Slots.TryGetValue(lastPeriod, out var last))
        {
            return false;
        }

        start = first.Start;
        end = last.End;
        return true;
    }

    public static (DateTimeOffset Start, DateTimeOffset End) ToDateTimeRange(
        DateOnly date,
        int firstPeriod,
        int lastPeriod,
        TimeZoneInfo? timeZone = null)
    {
        if (!TryGetRange(firstPeriod, lastPeriod, out var startTime, out var endTime))
        {
            throw new ArgumentOutOfRangeException(nameof(firstPeriod), "Tiết học phải nằm trong khoảng 1 đến 16.");
        }

        timeZone ??= TimeZoneInfo.Local;
        var start = date.ToDateTime(startTime, DateTimeKind.Unspecified);
        var end = date.ToDateTime(endTime, DateTimeKind.Unspecified);
        return (new DateTimeOffset(start, timeZone.GetUtcOffset(start)), new DateTimeOffset(end, timeZone.GetUtcOffset(end)));
    }
}
