using System.Text.RegularExpressions;
using IuhSchedule.Core.Importing;

namespace IuhSchedule.Infrastructure.Importing;

public sealed partial class StudentSchedulePdfParser : IScheduleDocumentParser
{
    private const int CodeColumn = 0;
    private const int NameColumn = 1;
    private const int PeriodColumn = 2;
    private const int LecturerColumn = 3;
    private const int RoomColumn = 4;
    private const int DateColumn = 5;

    [GeneratedRegex("^\\d{10}$", RegexOptions.CultureInvariant)]
    private static partial Regex CourseCodeRegex();

    public string Id => "iuh-student-schedule-v1";

    public int GetMatchScore(RawScheduleDocument document)
    {
        var text = ParserText.Normalize(document.FullText);
        var score = text.Contains("lich hoc sinh vien", StringComparison.Ordinal) ? 85 : 0;
        if (text.Contains("lich-hoc-lop-danh-nghia", StringComparison.Ordinal)) score += 10;
        if (text.Contains("ma lhp", StringComparison.Ordinal)) score += 5;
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
                "STUDENT_COLUMNS_NOT_FOUND",
                "Không tìm đủ các cột Mã LHP, Môn học, Tiết, Giảng viên, Phòng và Thời gian."));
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
                    .Where(word => Math.Abs(word.Top - anchor.Top) <= 55d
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
                        "STUDENT_ROW_REVIEW",
                        error ?? "Một hàng chưa đọc đủ dữ liệu.",
                        page.PageNumber,
                        $"p{page.PageNumber}:{anchor.Text}"));
                }
            }
        }

        if (entries.Count == 0)
        {
            issues.Add(new ImportIssue(ImportIssueSeverity.Error, "STUDENT_NO_EVENTS", "Không đọc được buổi học nào từ PDF."));
        }

        else
        {
            CanonicalizeStableText(entries);
        }

        return Task.FromResult<(IReadOnlyList<ParsedScheduleEntry>, IReadOnlyList<ImportIssue>)>((entries, issues));
    }

    private static void CanonicalizeStableText(List<ParsedScheduleEntry> entries)
    {
        foreach (var group in entries.GroupBy(entry => entry.CourseCode, StringComparer.Ordinal))
        {
            var canonicalName = group.Select(entry => entry.CourseName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .OrderByDescending(name => name.Length)
                .First();
            var canonicalLecturer = group.Select(entry => entry.Lecturer)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .OrderByDescending(name => name.Length)
                .FirstOrDefault() ?? string.Empty;
            for (var index = 0; index < entries.Count; index++)
            {
                var entry = entries[index];
                if (!string.Equals(entry.CourseCode, group.Key, StringComparison.Ordinal))
                {
                    continue;
                }

                var lecturer = entry.Lecturer;
                if (!string.IsNullOrWhiteSpace(lecturer)
                    && canonicalLecturer.StartsWith(lecturer, StringComparison.OrdinalIgnoreCase))
                {
                    lecturer = canonicalLecturer;
                }

                entries[index] = entry with { CourseName = canonicalName, Lecturer = lecturer };
            }
        }
    }

    private static DetectedColumnLayout? DetectLayout(RawScheduleDocument document)
    {
        foreach (var page in document.Pages)
        {
            var lhp = page.Words.FirstOrDefault(word => ParserText.Normalize(word.Text) == "lhp");
            if (lhp is null)
            {
                continue;
            }

            var band = page.Words.Where(word => Math.Abs(word.Top - lhp.Top) <= 8d).ToArray();
            var starts = new[]
            {
                FindLeft(band, "ma", 0d),
                FindLeft(band, "mon", lhp.Right),
                FindLeft(band, "tiet", lhp.Right),
                FindLeft(band, "giang", lhp.Right),
                FindLeft(band, "phong", lhp.Right),
                FindLeft(band, "thoi", lhp.Right)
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
        var nameWords = layout.GetColumn(rowWords, NameColumn).Where(word => word.Top > anchor.Top + 2d);
        var name = ParserText.CleanCourseName(ParserText.JoinWords(nameWords));
        var periods = layout.GetColumn(rowWords, PeriodColumn)
            .Where(word => Math.Abs(word.Top - anchor.Top) <= 25d
                           && int.TryParse(word.Text, out var value)
                           && value is >= 1 and <= 16)
            .OrderBy(word => word.Left)
            .Select(word => int.Parse(word.Text, System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
        var dateWord = layout.GetColumn(rowWords, DateColumn)
            .Where(word => ParserText.TryParseDate(word.Text, out _))
            .OrderBy(word => Math.Abs(word.Top - anchor.Top))
            .FirstOrDefault();

        if (string.IsNullOrWhiteSpace(name)
            || periods.Length < 2
            || dateWord is null
            || !ParserText.TryParseDate(dateWord.Text, out var date))
        {
            error = $"Không đọc đủ tên môn/ngày/tiết ở trang {pageNumber}, mã {anchor.Text}.";
            return false;
        }

        var allText = ParserText.JoinWords(rowWords);
        var firstPeriod = periods.Min();
        var lastPeriod = periods.Max();
        entry = new ParsedScheduleEntry
        {
            CourseName = name,
            CourseCode = anchor.Text,
            Type = ParserText.Classify(allText),
            Room = ParserText.CleanRoom(ParserText.JoinWords(layout.GetColumn(rowWords, RoomColumn))),
            Lecturer = ParserText.JoinWords(layout.GetColumn(rowWords, LecturerColumn)),
            StartDate = date,
            EndDate = date,
            FirstPeriod = firstPeriod,
            LastPeriod = lastPeriod,
            SourcePage = pageNumber,
            SourceEntryKey = $"p{pageNumber}:{anchor.Text}:{date:yyyyMMdd}:{firstPeriod}-{lastPeriod}",
            Confidence = 0.98d
        };
        return true;
    }
}
