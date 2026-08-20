namespace IuhSchedule.Core.Scheduling;

public static class WeeklyDateSeries
{
    public static IReadOnlyList<DateOnly> Expand(DateOnly startDate, DateOnly endDate)
    {
        if (endDate < startDate)
        {
            throw new ArgumentOutOfRangeException(nameof(endDate), "Ngày kết thúc phải sau ngày bắt đầu.");
        }

        if (endDate.DayNumber - startDate.DayNumber > 730)
        {
            throw new ArgumentOutOfRangeException(nameof(endDate), "Khoảng lặp không được quá 2 năm.");
        }

        var result = new List<DateOnly>();
        for (var date = startDate; date <= endDate; date = date.AddDays(7))
        {
            result.Add(date);
        }

        return result;
    }
}
