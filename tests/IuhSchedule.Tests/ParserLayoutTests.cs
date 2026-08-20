using IuhSchedule.Core.Importing;
using IuhSchedule.Core.Models;
using IuhSchedule.Infrastructure.Importing;

namespace IuhSchedule.Tests;

public sealed class ParserLayoutTests
{
    [Fact]
    public async Task UnknownLayoutFailsSafeWithoutGuessingEvents()
    {
        var unknownDocument = Document(
            "Tài liệu không phải thời khóa biểu",
            [new DocumentWord("Nội dung", 1, 20d, 20d, 80d, 35d)]);
        var importer = new ScheduleImportService(
            new StubExtractor(unknownDocument),
            [new CreditSchedulePdfParser(), new StudentSchedulePdfParser()]);

        var result = await importer.ImportAsync("unknown.pdf");

        Assert.Equal("unsupported", result.ParserId);
        Assert.Empty(result.Events);
        var issue = Assert.Single(result.Issues);
        Assert.Equal(ImportIssueSeverity.Error, issue.Severity);
        Assert.Equal("PDF_LAYOUT_UNKNOWN", issue.Code);
        Assert.True(result.RequiresReview);
    }

    [Fact]
    public async Task CreditParserDetectsShiftedColumnsByHeaderLabels()
    {
        var words = new List<DocumentWord>();
        AddHeader(words, 1, 700d,
            (100d, "STT"), (180d, "Mã"), (210d, "học"), (240d, "phần"),
            (330d, "Tên"), (470d, "Số"), (540d, "Thứ"), (610d, "Tiết"),
            (700d, "Loại"), (790d, "Phòng"), (880d, "Nhóm"), (940d, "Giờ"),
            (990d, "Bắt"), (1080d, "Kết"), (1170d, "Mã"), (1260d, "Giảng"));
        Add(words, 1, 600d, 100d, "1");
        Add(words, 1, 600d, 180d, "429700000001");
        Add(words, 1, 600d, 330d, "Mạng");
        Add(words, 1, 600d, 390d, "máy");
        Add(words, 1, 600d, 540d, "2");
        Add(words, 1, 600d, 610d, "4");
        Add(words, 1, 600d, 650d, "6");
        Add(words, 1, 600d, 700d, "Lý");
        Add(words, 1, 590d, 700d, "thuyết");
        Add(words, 1, 610d, 790d, "Trực");
        Add(words, 1, 590d, 790d, "tuyến");
        Add(words, 1, 600d, 990d, "24/08/2026");
        Add(words, 1, 600d, 1080d, "31/08/2026");
        Add(words, 1, 600d, 1260d, "Nguyễn");
        Add(words, 1, 590d, 1260d, "Văn A");
        var document = Document("LỊCH HỌC TÍN CHỈ Loại lịch Mã học phần", words);

        var parser = new CreditSchedulePdfParser();
        var parsed = await parser.ParseAsync(document);

        var entry = Assert.Single(parsed.Entries);
        Assert.Empty(parsed.Issues);
        Assert.Equal("Mạng máy", entry.CourseName);
        Assert.Equal(ScheduleEventType.Online, entry.Type);
        Assert.Equal(4, entry.FirstPeriod);
        Assert.Equal(6, entry.LastPeriod);
        Assert.Equal(DayOfWeek.Monday, entry.DayOfWeek);
    }

    [Fact]
    public async Task StudentParserDetectsShiftedColumnsAndPracticeType()
    {
        var words = new List<DocumentWord>();
        AddHeader(words, 1, 700d,
            (180d, "Mã"), (220d, "LHP"), (350d, "Môn"), (410d, "học"),
            (560d, "Tiết"), (620d, "học"), (690d, "Giảng"), (760d, "viên"),
            (840d, "Phòng"), (920d, "học"), (1010d, "Thời"), (1080d, "gian"));
        Add(words, 1, 580d, 180d, "4297000001");
        Add(words, 1, 630d, 350d, "Điện");
        Add(words, 1, 620d, 410d, "tử");
        Add(words, 1, 555d, 350d, "(Thực");
        Add(words, 1, 545d, 410d, "hành:30)");
        Add(words, 1, 580d, 560d, "1");
        Add(words, 1, 580d, 600d, "3");
        Add(words, 1, 580d, 690d, "Trần");
        Add(words, 1, 570d, 730d, "Thị B");
        Add(words, 1, 580d, 840d, "H6.1");
        Add(words, 1, 580d, 1010d, "24/08/2026");
        var document = Document("Lịch Học Sinh Viên Mã LHP", words);

        var parser = new StudentSchedulePdfParser();
        var parsed = await parser.ParseAsync(document);

        var entry = Assert.Single(parsed.Entries);
        Assert.Empty(parsed.Issues);
        Assert.Equal("Điện tử", entry.CourseName);
        Assert.Equal(ScheduleEventType.Practice, entry.Type);
        Assert.Equal(new DateOnly(2026, 8, 24), entry.StartDate);
    }

    private static RawScheduleDocument Document(string text, IReadOnlyList<DocumentWord> words) =>
        new("test.pdf", "test.pdf", "test-hash", [new RawDocumentPage(1, text, words)]);

    private static void AddHeader(
        ICollection<DocumentWord> words,
        int page,
        double top,
        params (double Left, string Text)[] items)
    {
        foreach (var item in items)
        {
            Add(words, page, top, item.Left, item.Text);
        }
    }

    private static void Add(ICollection<DocumentWord> words, int page, double top, double left, string text) =>
        words.Add(new DocumentWord(text, page, left, top - 10d, left + Math.Max(10d, text.Length * 6d), top));

    private sealed class StubExtractor(RawScheduleDocument document) : IPdfTextExtractor
    {
        public Task<RawScheduleDocument> ExtractAsync(string pdfPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(document);
    }
}
