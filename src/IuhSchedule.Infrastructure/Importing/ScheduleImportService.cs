using System.Diagnostics;
using IuhSchedule.Core.Importing;
using IuhSchedule.Core.Models;

namespace IuhSchedule.Infrastructure.Importing;

public sealed record ScheduleImportLimits(
    int MaxExpandedDays = 3660,
    int MaxEvents = 20_000);

public sealed class ScheduleImportService(
    IPdfTextExtractor extractor,
    IEnumerable<IScheduleDocumentParser> parsers,
    ScheduleImportLimits? limits = null)
{
    private readonly IReadOnlyList<IScheduleDocumentParser> _parsers = parsers.ToArray();
    private readonly ScheduleImportLimits _limits = ValidateLimits(limits ?? new ScheduleImportLimits());

    private static ScheduleImportLimits ValidateLimits(ScheduleImportLimits value)
    {
        if (value.MaxExpandedDays <= 0 || value.MaxEvents <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "Giới hạn import phải lớn hơn 0.");
        }

        return value;
    }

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
                stopwatch.Elapsed)
            {
                SourceFilePath = document.FullPath,
                SourceSnapshotBytes = document.SnapshotBytes
            };
        }

        var parsed = await parser.Parser.ParseAsync(document, cancellationToken).ConfigureAwait(false);
        var issues = parsed.Issues.ToList();
        var expanded = new List<ScheduleEvent>();
        foreach (var entry in parsed.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (expanded.Count >= _limits.MaxEvents)
            {
                issues.Add(new ImportIssue(
                    ImportIssueSeverity.Error,
                    "PDF_EVENT_LIMIT",
                    $"PDF vượt giới hạn {_limits.MaxEvents} buổi; phần còn lại không bị áp dụng.",
                    entry.SourcePage,
                    entry.SourceEntryKey));
                break;
            }

            if (entry.StartDate == default || entry.EndDate == default || entry.EndDate < entry.StartDate)
            {
                issues.Add(new ImportIssue(
                    ImportIssueSeverity.Error,
                    "PDF_ROW_NOT_EXPANDED",
                    $"Bỏ qua hàng có khoảng ngày không hợp lệ: {entry.CourseName}.",
                    entry.SourcePage,
                    entry.SourceEntryKey));
                continue;
            }

            var dayCount = entry.EndDate.DayNumber - entry.StartDate.DayNumber + 1;
            if (dayCount > _limits.MaxExpandedDays)
            {
                issues.Add(new ImportIssue(
                    ImportIssueSeverity.Error,
                    "PDF_EXPANSION_LIMIT",
                    $"Hàng {entry.CourseName} vượt giới hạn số ngày mở rộng ({_limits.MaxExpandedDays}).",
                    entry.SourcePage,
                    entry.SourceEntryKey));
                continue;
            }

            foreach (var scheduleEvent in entry.Expand(document.Sha256))
            {
                if (expanded.Count >= _limits.MaxEvents)
                {
                    issues.Add(new ImportIssue(
                        ImportIssueSeverity.Error,
                        "PDF_EVENT_LIMIT",
                        $"PDF vượt giới hạn {_limits.MaxEvents} buổi; phần còn lại không bị áp dụng.",
                        entry.SourcePage,
                        entry.SourceEntryKey));
                    break;
                }

                expanded.Add(scheduleEvent);
            }

        }

        var events = ResolveSemanticOverlaps(expanded, issues);
        stopwatch.Stop();
        return new ImportResult(parser.Parser.Id, document.Sha256, events, issues, stopwatch.Elapsed)
        {
            SourceFilePath = document.FullPath,
            SourceSnapshotBytes = document.SnapshotBytes
        };
    }

    private static ScheduleEvent[] ResolveSemanticOverlaps(
        IEnumerable<ScheduleEvent> source,
        List<ImportIssue> issues)
    {
        var result = new List<ScheduleEvent>();
        foreach (var group in source.GroupBy(item => item.ReconciliationKey, StringComparer.Ordinal))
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
