using IuhSchedule.Core.Models;

namespace IuhSchedule.Core.Importing;

public enum ImportIssueSeverity
{
    Information,
    Warning,
    Error
}

public sealed record ImportIssue(
    ImportIssueSeverity Severity,
    string Code,
    string Message,
    int? PageNumber = null,
    string? SourceEntryKey = null);

public sealed record ImportResult(
    string ParserId,
    string DocumentHash,
    IReadOnlyList<ScheduleEvent> Events,
    IReadOnlyList<ImportIssue> Issues,
    TimeSpan Elapsed)
{
    public bool RequiresReview => Issues.Any(issue => issue.Severity is ImportIssueSeverity.Warning or ImportIssueSeverity.Error)
                                  || Events.Any(scheduleEvent => scheduleEvent.Confidence < 0.85d);
}

public interface IScheduleDocumentParser
{
    string Id { get; }
    int GetMatchScore(RawScheduleDocument document);
    Task<(IReadOnlyList<ParsedScheduleEntry> Entries, IReadOnlyList<ImportIssue> Issues)> ParseAsync(
        RawScheduleDocument document,
        CancellationToken cancellationToken = default);
}

public interface IPdfTextExtractor
{
    Task<RawScheduleDocument> ExtractAsync(string pdfPath, CancellationToken cancellationToken = default);
}

