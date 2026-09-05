using IuhSchedule.Core.Models;

namespace IuhSchedule.Core.Changes;

public static class ScheduleDiffService
{
    public static IReadOnlyList<ScheduleChange> Compare(
        IEnumerable<ScheduleEvent> currentEvents,
        IEnumerable<ScheduleEvent> incomingEvents)
    {
        var current = currentEvents.Where(item => !item.IsDeleted).GroupBy(item => item.CourseDayKey)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        var incoming = incomingEvents.Where(item => !item.IsDeleted).GroupBy(item => item.CourseDayKey)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        var dayKeys = current.Keys.Union(incoming.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var changes = new List<ScheduleChange>();

        foreach (var dayKey in dayKeys)
        {
            current.TryGetValue(dayKey, out var currentDay);
            incoming.TryGetValue(dayKey, out var incomingDay);
            currentDay ??= [];
            incomingDay ??= [];
            CompareDay(currentDay, incomingDay, changes);
        }

        return changes;
    }

    private static void CompareDay(
        IReadOnlyList<ScheduleEvent> currentDay,
        IReadOnlyList<ScheduleEvent> incomingDay,
        List<ScheduleChange> changes)
    {
        var currentByTime = currentDay.GroupBy(item => item.ReconciliationKey)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        var incomingByTime = incomingDay.GroupBy(item => item.ReconciliationKey)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        var unmatchedCurrent = new List<ScheduleEvent>();
        var unmatchedIncoming = new List<ScheduleEvent>();

        foreach (var timeKey in currentByTime.Keys.Union(incomingByTime.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            currentByTime.TryGetValue(timeKey, out var currentGroup);
            incomingByTime.TryGetValue(timeKey, out var incomingGroup);
            currentGroup ??= [];
            incomingGroup ??= [];
            if (currentGroup.Count > 1 || incomingGroup.Count > 1)
            {
                changes.Add(new ScheduleChange(
                    ScheduleChangeKind.Conflict,
                    currentGroup.FirstOrDefault(),
                    incomingGroup.FirstOrDefault(),
                    ["Có nhiều buổi trùng đúng môn, ngày và giờ; cần người dùng chọn."]));
                continue;
            }

            var existing = currentGroup.SingleOrDefault();
            var replacement = incomingGroup.SingleOrDefault();
            if (existing is not null && replacement is not null)
            {
                AddComparison(existing, replacement, changes);
            }
            else if (existing is not null)
            {
                unmatchedCurrent.Add(existing);
            }
            else if (replacement is not null)
            {
                unmatchedIncoming.Add(replacement);
            }
        }

        if (unmatchedCurrent.Count == 1 && unmatchedIncoming.Count == 1)
        {
            AddComparison(unmatchedCurrent[0], unmatchedIncoming[0], changes);
            return;
        }

        foreach (var item in unmatchedCurrent)
        {
            changes.Add(new ScheduleChange(ScheduleChangeKind.Removed, item, null, []));
        }

        foreach (var item in unmatchedIncoming)
        {
            changes.Add(new ScheduleChange(ScheduleChangeKind.Added, null, item, []));
        }
    }

    private static void AddComparison(
        ScheduleEvent existing,
        ScheduleEvent replacement,
        List<ScheduleChange> changes)
    {
        var fields = GetChangedFields(existing, replacement);
        changes.Add(new ScheduleChange(
            fields.Count == 0 ? ScheduleChangeKind.Unchanged : ScheduleChangeKind.Modified,
            existing,
            replacement,
            fields));
    }

    private static List<string> GetChangedFields(ScheduleEvent current, ScheduleEvent incoming)
    {
        var fields = new List<string>();
        if (current.Start != incoming.Start || current.End != incoming.End) fields.Add("Thời gian");
        if (!string.Equals(current.Room, incoming.Room, StringComparison.OrdinalIgnoreCase)) fields.Add("Phòng");
        if (current.Type != incoming.Type) fields.Add("Loại lịch");
        if (!string.Equals(current.Lecturer, incoming.Lecturer, StringComparison.OrdinalIgnoreCase)) fields.Add("Giảng viên");
        if (!string.Equals(current.ClassCode, incoming.ClassCode, StringComparison.OrdinalIgnoreCase)) fields.Add("Mã lớp");
        if (!string.Equals(current.Group, incoming.Group, StringComparison.OrdinalIgnoreCase)) fields.Add("Nhóm");
        return fields;
    }
}
