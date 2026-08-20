using System.Diagnostics;
using IuhSchedule.Core.Importing;
using IuhSchedule.Core.Models;

namespace IuhSchedule.Infrastructure.Importing;

public sealed class ScheduleImportService(
    IPdfTextExtractor extractor,
    IEnumerable<IScheduleDocumentParser> parsers)
{
    private readonly IReadOnlyList<IScheduleDocumentParser> _parsers = parsers.ToArray();

    public async Task<ImportResult> ImportAsync(string pdfPath, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var document = await extractor.ExtractAsync(pdfPath, cancellationToken).ConfigureAwait(false);
        var parser = _parsers
            .Select(candidate => (Parser: candidate, Score: candidate.GetMatchScore(document)))
            .OrderByDescending(match => match.Score)
            .FirstOrDefault();

        if (parser.Parser is null || parser.Score < 30)
        {
            return new ImportResult(
                "unsupported",
                document.Sha256,
                [],
                [new ImportIssue(ImportIssueSeverity.Error, "PDF_LAYOUT_UNKNOWN", "Chưa nhận diện được bố cục PDF. Lịch cũ vẫn được giữ nguyên; hãy thêm lịch thủ công hoặc thử một file PDF khác.")],
                stopwatch.Elapsed);
        }

        var parsed = await parser.Parser.ParseAsync(document, cancellationToken).ConfigureAwait(false);
        var issues = parsed.Issues.ToList();
        var events = ResolveSemanticOverlaps(
            parsed.Entries.SelectMany(entry => entry.Expand(document.Sha256)),
            issues);
        stopwatch.Stop();
        return new ImportResult(parser.Parser.Id, document.Sha256, events, issues, stopwatch.Elapsed);
    }

    private static ScheduleEvent[] ResolveSemanticOverlaps(
        IEnumerable<ScheduleEvent> source,
        List<ImportIssue> issues)
    {
        var result = new List<ScheduleEvent>();
        foreach (var group in source.GroupBy(item => $"{item.CourseCode}|{item.Start:O}|{item.End:O}", StringComparer.Ordinal))
        {
            var items = group.ToArray();
            var maxPriority = items.Max(item => GetPriority(item.Type));
            var winners = items.Where(item => GetPriority(item.Type) == maxPriority)
                .DistinctBy(item => item.ContentKey)
                .ToArray();
            if (items.Length > winners.Length)
            {
                issues.Add(new ImportIssue(
                    ImportIssueSeverity.Information,
                    "PDF_OVERLAP_RESOLVED",
                    $"Đã ưu tiên {GetTypeName(winners[0].Type)} thay cho lịch tổng quát trùng giờ: {winners[0].CourseName} {winners[0].Start:dd/MM/yyyy HH:mm}.",
                    winners[0].SourcePage,
                    winners[0].SourceEntryKey));
            }

            if (winners.Length > 1)
            {
                issues.Add(new ImportIssue(
                    ImportIssueSeverity.Warning,
                    "PDF_OVERLAP_NEEDS_REVIEW",
                    $"Có {winners.Length} lựa chọn cùng giờ cho {winners[0].CourseName}; app giữ nguyên để người dùng chọn.",
                    winners[0].SourcePage,
                    winners[0].SourceEntryKey));
            }

            result.AddRange(winners);
        }

        return result.OrderBy(item => item.Start).ThenBy(item => item.CourseName, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private static int GetPriority(ScheduleEventType type) => type switch
    {
        ScheduleEventType.Exam => 4,
        ScheduleEventType.Online => 3,
        ScheduleEventType.Practice => 2,
        _ => 1
    };

    private static string GetTypeName(ScheduleEventType type) => type switch
    {
        ScheduleEventType.Exam => "lịch thi",
        ScheduleEventType.Online => "lịch online",
        ScheduleEventType.Practice => "lịch thực hành",
        _ => "lịch học thường"
    };
}
