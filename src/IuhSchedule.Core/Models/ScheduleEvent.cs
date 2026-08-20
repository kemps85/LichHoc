using System.Globalization;
using System.Text;

namespace IuhSchedule.Core.Models;

public sealed record ScheduleEvent
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string CourseName { get; init; }
    public string CourseCode { get; init; } = string.Empty;
    public string ClassCode { get; init; } = string.Empty;
    public required DateTimeOffset Start { get; init; }
    public required DateTimeOffset End { get; init; }
    public ScheduleEventType Type { get; init; } = ScheduleEventType.Regular;
    public string Room { get; init; } = string.Empty;
    public string Lecturer { get; init; } = string.Empty;
    public string Group { get; init; } = string.Empty;
    public string Notes { get; init; } = string.Empty;
    public ScheduleSourceKind SourceKind { get; init; } = ScheduleSourceKind.Manual;
    public string SourceDocumentHash { get; init; } = string.Empty;
    public string SourceEntryKey { get; init; } = string.Empty;
    public int? SourcePage { get; init; }
    public double Confidence { get; init; } = 1d;
    public bool IsUserModified { get; init; }
    public bool IsDeleted { get; init; }
    public string OverridesMatchKey { get; init; } = string.Empty;
    public IReadOnlyList<TimeSpan> ReminderOffsets { get; init; } = [TimeSpan.FromMinutes(15)];

    public string CourseDayKey => $"{Normalize(string.IsNullOrWhiteSpace(CourseCode) ? CourseName : CourseCode)}|{Start:yyyy-MM-dd}";

    public string MatchKey => $"{CourseDayKey}|{Start:HH:mm}|{End:HH:mm}";

    public string ContentKey => string.Join('|',
        MatchKey,
        Start.ToString("HH:mm", CultureInfo.InvariantCulture),
        End.ToString("HH:mm", CultureInfo.InvariantCulture),
        Type,
        Normalize(Room),
        Normalize(Group));

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(CourseName))
        {
            throw new InvalidOperationException("Tên môn học không được để trống.");
        }

        if (End <= Start)
        {
            throw new InvalidOperationException("Giờ kết thúc phải sau giờ bắt đầu.");
        }

        if (Confidence is < 0 or > 1)
        {
            throw new InvalidOperationException("Độ tin cậy phải nằm trong khoảng 0 đến 1.");
        }
    }

    private static string Normalize(string value)
    {
        var decomposed = value.Trim().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(char.ToUpperInvariant(character));
            }
        }

        return string.Join(' ', builder.ToString().Normalize(NormalizationForm.FormC)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
