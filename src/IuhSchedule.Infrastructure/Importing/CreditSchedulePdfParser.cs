using System.Text.RegularExpressions;
using IuhSchedule.Core.Importing;

namespace IuhSchedule.Infrastructure.Importing;

public sealed partial class CreditSchedulePdfParser : IScheduleDocumentParser
{
    private const int SttColumn = 0;
    private const int CodeColumn = 1;
    private const int NameColumn = 2;
    private const int WeekdayColumn = 4;
    private const int PeriodColumn = 5;
    private const int TypeColumn = 6;
    private const int RoomColumn = 7;
    private const int GroupColumn = 8;
    private const int StartDateColumn = 10;
    private const int EndDateColumn = 11;
    private const int LecturerColumn = 13;

    [GeneratedRegex("^\\d{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex CourseCodeRegex();

    public string Id => "iuh-credit-schedule-v1";

    public int GetMatchScore(RawScheduleDocument document)
    {
        var text = ParserText.Normalize(document.FullText);
        var score = text.Contains("lich hoc", StringComparison.Ordinal)
                    && text.Contains("tin chi", StringComparison.Ordinal)
            ? 80
            : 0;
        if (text.Contains("loai lich", StringComparison.Ordinal)) score += 10;
        if (text.Contains("ma hoc phan", StringComparison.Ordinal)) score += 10;
        return score;
    }

    public Task<(IReadOnlyList<ParsedScheduleEntry> Entries, IReadOnlyList<ImportIssue> Issues)> ParseAsync(
        RawScheduleDocument document,
        CancellationToken cancellationToken = default)
    {
        var issues = new List<ImportIssue>();
        var layout = DetectLayout(document);
        if (layout is null)
        {
            issues.Add(new ImportIssue(
                ImportIssueSeverity.Error,
                "CREDIT_COLUMNS_NOT_FOUND",
                "Không tìm đủ các cột chính của lịch tín chỉ. Lịch cũ vẫn được giữ nguyên; bạn có thể thêm lịch thủ công."));
            return Task.FromResult<(IReadOnlyList<ParsedScheduleEntry>, IReadOnlyList<ImportIssue>)>(([], issues));
        }

        var entries = new List<ParsedScheduleEntry>();
        foreach (var page in document.Pages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var anchors = page.Words.Where(word => CourseCodeRegex().IsMatch(word.Text.Trim()))
                .OrderByDescending(word => word.Top)
                .ToArray();
            foreach (var anchor in anchors)
            {
                var rowWords = page.Words
                    .Where(word => Math.Abs(word.Top - anchor.Top) <= 23d
                                   && ReferenceEquals(FindNearestAnchor(word, anchors), anchor))
                    .ToArray();
                if (TryParseRow(page.PageNumber, anchor, rowWords, layout, out var entry, out var error))
                {
                    entries.Add(entry!);
                }
                else
                {
                    issues.Add(new ImportIssue(
                        ImportIssueSeverity.Warning,
                        "CREDIT_ROW_REVIEW",
                        error ?? "Một hàng chưa đọc đủ dữ liệu.",
                        page.PageNumber,
                        $"p{page.PageNumber}:{anchor.Text}"));
                }
            }
        }

        if (entries.Count == 0)
        {
            issues.Add(new ImportIssue(ImportIssueSeverity.Error, "CREDIT_NO_EVENTS", "Không đọc được buổi học nào từ PDF."));
        }

        return Task.FromResult<(IReadOnlyList<ParsedScheduleEntry>, IReadOnlyList<ImportIssue>)>((entries, issues));
    }

    private static DetectedColumnLayout? DetectLayout(RawScheduleDocument document)
    {
        foreach (var page in document.Pages)
        {
            var stt = page.Words.FirstOrDefault(word => ParserText.Normalize(word.Text) == "stt");
            if (stt is null)
            {
                continue;
            }

            var band = page.Words.Where(word => Math.Abs(word.Top - stt.Top) <= 25d).ToArray();
            var starts = new List<double>
            {
                stt.Left,
                FindLeft(band, "ma", stt.Left + 5d),
                FindLeft(band, "ten", stt.Left + 20d),
                FindLeft(band, "so", stt.Left + 30d),
                FindLeft(band, "thu", stt.Left + 40d),
                FindLeft(band, "tiet", stt.Left + 50d),
                FindLeft(band, "loai", stt.Left + 60d),
                FindLeft(band, "phong", stt.Left + 70d),
                FindLeft(band, "nhom", stt.Left + 80d),
                FindLeft(band, "gio", stt.Left + 90d),
                FindLeft(band, "bat", stt.Left + 100d),
                FindLeft(band, "ket", stt.Left + 110d),
                FindLeft(band, "ma", stt.Left + 120d),
                FindLeft(band, "giang", stt.Left + 130d)
            };
            if (starts.All(value => !double.IsNaN(value)) && starts.SequenceEqual(starts.Order()))
            {
                return new DetectedColumnLayout(starts);
            }
        }

        return null;
    }

    private static double FindLeft(IEnumerable<DocumentWord> words, string normalizedText, double minLeft) =>
        words.Where(word => word.Left >= minLeft && ParserText.Normalize(word.Text) == normalizedText)
            .OrderBy(word => word.Left)
            .Select(word => word.Left)
            .FirstOrDefault(double.NaN);

    private static DocumentWord? FindNearestAnchor(DocumentWord word, IReadOnlyList<DocumentWord> anchors) =>
        anchors.OrderBy(anchor => Math.Abs(anchor.Top - word.Top)).FirstOrDefault();

    private static bool TryParseRow(
        int pageNumber,
        DocumentWord anchor,
        IReadOnlyList<DocumentWord> rowWords,
        DetectedColumnLayout layout,
        out ParsedScheduleEntry? entry,
        out string? error)
    {
        entry = null;
        error = null;
        var name = ParserText.CleanCourseName(ParserText.JoinWords(layout.GetColumn(rowWords, NameColumn)));
        var weekdayValues = layout.GetColumn(rowWords, WeekdayColumn)
            .Where(word => int.TryParse(word.Text, out var value) && value is >= 2 and <= 8)
            .OrderBy(word => Math.Abs(word.Top - anchor.Top))
            .Select(word => int.Parse(word.Text, System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
        var periodWords = layout.GetColumn(rowWords, PeriodColumn);
        var dates = layout.GetColumn(rowWords, StartDateColumn)
            .Concat(layout.GetColumn(rowWords, EndDateColumn))
            .Where(word => ParserText.TryParseDate(word.Text, out _))
            .OrderBy(word => word.Left)
            .ToArray();
        var periods = periodWords.Where(word => int.TryParse(word.Text, out var value) && value is >= 1 and <= 16)
            .OrderByDescending(word => word.Top).ThenBy(word => word.Left)
            .Select(word => int.Parse(word.Text, System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();

        if (string.IsNullOrWhiteSpace(name)
            || weekdayValues.Length == 0
            || periods.Length < 2
            || dates.Length < 2
            || !ParserText.TryParseDate(dates[0].Text, out var startDate)
            || !ParserText.TryParseDate(dates[1].Text, out var endDate))
        {
            error = $"Không đọc đủ tên môn/ngày/thứ/tiết ở trang {pageNumber}, mã {anchor.Text}.";
            return false;
        }

        var weekday = weekdayValues[0];

        var typeText = ParserText.JoinWords(layout.GetColumn(rowWords, TypeColumn));
        var roomText = ParserText.JoinWords(layout.GetColumn(rowWords, RoomColumn));
        var allText = ParserText.JoinWords(rowWords);
        var firstPeriod = periods.Min();
        var lastPeriod = periods.Max();
        entry = new ParsedScheduleEntry
        {
            CourseName = name,
            CourseCode = anchor.Text,
            Type = ParserText.Classify($"{typeText} {roomText} {allText}"),
            Room = ParserText.CleanRoom(roomText),
            Lecturer = ParserText.JoinWords(layout.GetColumn(rowWords, LecturerColumn)),
            Group = ParserText.JoinWords(layout.GetColumn(rowWords, GroupColumn)),
            StartDate = startDate,
            EndDate = endDate,
            DayOfWeek = weekday == 8 ? DayOfWeek.Sunday : (DayOfWeek)(weekday - 1),
            FirstPeriod = firstPeriod,
            LastPeriod = lastPeriod,
            SourcePage = pageNumber,
            SourceEntryKey = $"p{pageNumber}:{anchor.Text}:{startDate:yyyyMMdd}:{firstPeriod}-{lastPeriod}",
            Confidence = 0.98d
        };
        return true;
    }
}
