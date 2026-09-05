using System.Diagnostics;
using IuhSchedule.Core.Changes;
using IuhSchedule.Core.Models;
using IuhSchedule.Infrastructure.Importing;
using IuhSchedule.Infrastructure.Pdf;
using Xunit.Sdk;

namespace IuhSchedule.Tests;

public sealed class LocalPdfIntegrationTests
{
    [Fact]
    public async Task ProvidedCreditPdfImportsWithPinnedSnapshotAndExpectedRows()
    {
        var creditPath = Environment.GetEnvironmentVariable("IUH_TEST_PDF")
                         ?? @"C:\Users\ASUS\Downloads\download.pdf";
        if (!File.Exists(creditPath)) throw SkipException.ForSkip($"Thiếu fixture PDF tự kiểm tra: {creditPath}");

        var importer = new ScheduleImportService(
            new PdfTextExtractor(),
            [new CreditSchedulePdfParser(), new StudentSchedulePdfParser()]);
        var stopwatch = Stopwatch.StartNew();
        var credit = await importer.ImportAsync(creditPath);
        stopwatch.Stop();

        Assert.Equal("iuh-credit-schedule-v1", credit.ParserId);
        Assert.Equal("8be0a508c71d4bf48931a34f35a2f8c4e7fb9b86d8f1e5954bb3455eb56b6677", credit.DocumentHash);
        Assert.NotNull(credit.SourceSnapshotBytes);
        Assert.Equal(new FileInfo(creditPath).Length, credit.SourceSnapshotBytes!.LongLength);
        Assert.Equal(127, credit.Events.Count);
        Assert.Equal(12, credit.Events.Count(item => item.Type == ScheduleEventType.Online));
        Assert.Equal(35, credit.Events.Count(item => item.Type == ScheduleEventType.Practice));
        Assert.Equal(5, credit.Events.Count(item => item.Type == ScheduleEventType.Exam));
        Assert.DoesNotContain(credit.Issues, issue => issue.Code == "PDF_OVERLAP_NEEDS_REVIEW");
        var initialCreditChanges = ScheduleDiffService.Compare([], credit.Events);
        Assert.Equal(127, initialCreditChanges.Count(change => change.Kind == ScheduleChangeKind.Added));
        Assert.DoesNotContain(initialCreditChanges, change => change.Kind == ScheduleChangeKind.Conflict);
        Assert.DoesNotContain(credit.Issues, issue => issue.Severity == IuhSchedule.Core.Importing.ImportIssueSeverity.Error);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Import mất {stopwatch.Elapsed.TotalSeconds:F2} giây.");
    }

    [Fact]
    public async Task OptionalStudentPdfReportsMissingFixtureInsteadOfPassingSilently()
    {
        var studentPath = Environment.GetEnvironmentVariable("IUH_STUDENT_TEST_PDF")
                          ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LichHocVy.pdf");
        if (!File.Exists(studentPath)) throw SkipException.ForSkip($"Thiếu fixture PDF student tùy chọn: {studentPath}");

        var importer = new ScheduleImportService(
            new PdfTextExtractor(),
            [new CreditSchedulePdfParser(), new StudentSchedulePdfParser()]);
        var student = await importer.ImportAsync(studentPath);

        Assert.Equal("iuh-student-schedule-v1", student.ParserId);
        Assert.Equal(42, student.Events.Count);
        Assert.False(student.RequiresReview);
    }
}
