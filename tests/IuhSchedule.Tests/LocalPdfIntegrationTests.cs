using System.Diagnostics;
using IuhSchedule.Core.Changes;
using IuhSchedule.Core.Models;
using IuhSchedule.Infrastructure.Importing;
using IuhSchedule.Infrastructure.Pdf;

namespace IuhSchedule.Tests;

public sealed class LocalPdfIntegrationTests
{
    [Fact]
    public async Task ProvidedPdfSamplesImportWithinPerformanceBudgetWhenAvailable()
    {
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var creditPath = Path.Combine(downloads, "download.pdf");
        var studentPath = Path.Combine(downloads, "LichHocVy.pdf");
        if (!File.Exists(creditPath) || !File.Exists(studentPath))
        {
            return;
        }

        var importer = new ScheduleImportService(
            new PdfTextExtractor(),
            [new CreditSchedulePdfParser(), new StudentSchedulePdfParser()]);
        var stopwatch = Stopwatch.StartNew();
        var credit = await importer.ImportAsync(creditPath);
        var student = await importer.ImportAsync(studentPath);
        stopwatch.Stop();

        Assert.Equal("iuh-credit-schedule-v1", credit.ParserId);
        Assert.Equal(126, credit.Events.Count);
        Assert.Equal(12, credit.Events.Count(item => item.Type == ScheduleEventType.Online));
        Assert.Equal(34, credit.Events.Count(item => item.Type == ScheduleEventType.Practice));
        Assert.Equal(5, credit.Events.Count(item => item.Type == ScheduleEventType.Exam));
        Assert.Single(credit.Issues, issue => issue.Code == "PDF_OVERLAP_NEEDS_REVIEW");
        var initialCreditChanges = ScheduleDiffService.Compare([], credit.Events);
        Assert.Equal(124, initialCreditChanges.Count(change => change.Kind == ScheduleChangeKind.Added));
        Assert.Single(initialCreditChanges, change => change.Kind == ScheduleChangeKind.Conflict);
        Assert.Equal("iuh-student-schedule-v1", student.ParserId);
        Assert.Equal(42, student.Events.Count);
        Assert.False(student.RequiresReview);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Import mất {stopwatch.Elapsed.TotalSeconds:F2} giây.");
    }
}
