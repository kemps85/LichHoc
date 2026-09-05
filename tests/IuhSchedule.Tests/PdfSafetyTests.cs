using IuhSchedule.Core.Importing;
using IuhSchedule.Infrastructure.Importing;
using IuhSchedule.Infrastructure.Pdf;

namespace IuhSchedule.Tests;

public sealed class PdfSafetyTests
{
    [Fact]
    public async Task ExtractorRejectsFileThatExceedsConfiguredLimitBeforeParsing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"iuh-pdf-limit-{Guid.NewGuid():N}.pdf");
        try
        {
            await File.WriteAllBytesAsync(path, new byte[5]);
            var extractor = new PdfTextExtractor(new PdfExtractionLimits(MaxFileBytes: 4));

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => extractor.ExtractAsync(path));

            Assert.Contains("vượt giới hạn", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task ImportRejectsDateExpansionThatWouldLoseRows()
    {
        var document = new RawScheduleDocument("test.pdf", "test.pdf", "hash", []);
        var parser = new StubParser(new ParsedScheduleEntry
        {
            CourseName = "Môn dài ngày",
            StartDate = new DateOnly(2026, 8, 24),
            EndDate = new DateOnly(2026, 8, 27),
            FirstPeriod = 1,
            LastPeriod = 2,
            SourcePage = 1
        });
        var importer = new ScheduleImportService(
            new StubExtractor(document),
            [parser],
            new ScheduleImportLimits(MaxExpandedDays: 2, MaxEvents: 100));

        var result = await importer.ImportAsync("test.pdf");

        Assert.Empty(result.Events);
        var issue = Assert.Single(result.Issues, item => item.Code == "PDF_EXPANSION_LIMIT");
        Assert.Equal(ImportIssueSeverity.Error, issue.Severity);
        Assert.False(result.CanBeApplied);
    }

    private sealed class StubExtractor(RawScheduleDocument document) : IPdfTextExtractor
    {
        public Task<RawScheduleDocument> ExtractAsync(string pdfPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(document);
    }

    private sealed class StubParser(ParsedScheduleEntry entry) : IScheduleDocumentParser
    {
        public string Id => "stub";

        public int GetMatchScore(RawScheduleDocument document) => 100;

        public Task<(IReadOnlyList<ParsedScheduleEntry> Entries, IReadOnlyList<ImportIssue> Issues)> ParseAsync(
            RawScheduleDocument document,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<(IReadOnlyList<ParsedScheduleEntry>, IReadOnlyList<ImportIssue>)>(([entry], []));
    }
}
