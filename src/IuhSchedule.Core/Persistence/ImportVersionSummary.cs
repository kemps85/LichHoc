using IuhSchedule.Core.Changes;
using IuhSchedule.Core.Importing;
using IuhSchedule.Core.Models;
using IuhSchedule.Core.Themes;

namespace IuhSchedule.Core.Persistence;

public sealed record ImportVersionSummary(
    Guid Id,
    string DocumentHash,
    string FileName,
    string ParserId,
    DateTimeOffset ImportedAt,
    int EventCount,
    bool IsActive,
    bool RequiresReview);

public sealed record ImportPreview(
    ImportResult Import,
    IReadOnlyList<ScheduleChange> Changes,
    bool IsSameDocument)
{
    public int AddedCount => Changes.Count(change => change.Kind == ScheduleChangeKind.Added);
    public int ModifiedCount => Changes.Count(change => change.Kind == ScheduleChangeKind.Modified);
    public int RemovedCount => Changes.Count(change => change.Kind == ScheduleChangeKind.Removed);
    public int ConflictCount => Changes.Count(change => change.Kind == ScheduleChangeKind.Conflict);
}

public interface IScheduleStore
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ScheduleEvent>> GetEventsAsync(CancellationToken cancellationToken = default);
    Task<ImportPreview> PreviewImportAsync(ImportResult import, CancellationToken cancellationToken = default);
    Task<Guid> ApplyImportAsync(ImportResult import, string fileName, CancellationToken cancellationToken = default);
    Task<bool> UndoLastImportAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ImportVersionSummary>> GetImportHistoryAsync(CancellationToken cancellationToken = default);
    Task SaveUserEventAsync(ScheduleEvent scheduleEvent, CancellationToken cancellationToken = default);
    Task DeleteEventAsync(ScheduleEvent scheduleEvent, CancellationToken cancellationToken = default);
    Task<UiThemeDefinition> GetThemeAsync(CancellationToken cancellationToken = default);
    Task SaveThemeAsync(UiThemeDefinition theme, CancellationToken cancellationToken = default);
}
