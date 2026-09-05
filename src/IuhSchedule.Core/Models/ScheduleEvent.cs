using System.Globalization;
using System.Text;

namespace IuhSchedule.Core.Models;

public sealed record ScheduleEvent
{
    public const int CurrentPayloadVersion = 1;

    /// <summary>
    /// Version of the persisted event payload. Missing values from legacy JSON
    /// deserialize to v1; future values are rejected instead of being silently
    /// normalized as if they were current.
    /// </summary>
    public int PayloadVersion { get; init; } = CurrentPayloadVersion;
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
    /// <summary>
    /// New reconciliation identity captured when a PDF row is edited or deleted.
    /// The legacy <see cref="OverridesMatchKey"/> remains populated for databases
    /// written by older builds and is intentionally read during migration.
    /// </summary>
    public string OverridesReconciliationKey { get; init; } = string.Empty;
    public string OverridesMatchKey { get; init; } = string.Empty;
    public IReadOnlyList<TimeSpan> ReminderOffsets { get; init; } = [TimeSpan.FromMinutes(15)];

    public string CourseDayKey => $"{Normalize(string.IsNullOrWhiteSpace(CourseCode) ? CourseName : CourseCode)}|{Start:yyyy-MM-dd}";

    public string MatchKey => $"{CourseDayKey}|{Start:HH:mm}|{End:HH:mm}";

    /// <summary>
    /// Reconciliation identity for imported rows. Different class/group rows can
    /// legitimately share the same course, date, and time (for example exams).
    /// Keep MatchKey unchanged for existing user-override/tombstone compatibility.
    /// </summary>
    public string ReconciliationKey => $"{MatchKey}|{Normalize(ClassCode)}|{Normalize(Group)}";

    public IReadOnlyList<string> OverrideIdentityKeys => new[]
    {
        OverridesReconciliationKey,
        OverridesMatchKey
    }.Where(key => !string.IsNullOrWhiteSpace(key)).Distinct(StringComparer.Ordinal).ToArray();

    public bool HasNewOverrideIdentity => !string.IsNullOrWhiteSpace(OverridesReconciliationKey);

    public string ContentKey => string.Join('|',
        MatchKey,
        Normalize(ClassCode),
        Start.ToString("HH:mm", CultureInfo.InvariantCulture),
        End.ToString("HH:mm", CultureInfo.InvariantCulture),
        Type,
        Normalize(Room),
        Normalize(Lecturer),
        Normalize(Group));

    public void Validate(bool validateReminderOffsets = true)
    {
        if (PayloadVersion is < 1 or > CurrentPayloadVersion)
        {
            throw new InvalidOperationException($"Payload lịch không tương thích: v{PayloadVersion}.");
        }

        if (string.IsNullOrWhiteSpace(CourseName))
        {
            throw new InvalidOperationException("Tên môn học không được để trống.");
        }

        if (End <= Start)
        {
            throw new InvalidOperationException("Giờ kết thúc phải sau giờ bắt đầu.");
        }

        if (!double.IsFinite(Confidence) || Confidence is < 0 or > 1)
        {
            throw new InvalidOperationException("Độ tin cậy phải nằm trong khoảng 0 đến 1.");
        }

        if (validateReminderOffsets && (ReminderOffsets is null || ReminderOffsets.Any(offset => offset < TimeSpan.Zero)))
        {
            throw new InvalidOperationException("Khoảng nhắc lịch không hợp lệ.");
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
