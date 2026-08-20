using System.Text.Json;
using IuhSchedule.Infrastructure.Importing;
using IuhSchedule.Infrastructure.Pdf;

Console.OutputEncoding = System.Text.Encoding.UTF8;
if (args.Length < 2)
{
    PrintUsage();
    return 2;
}

var extractor = new PdfTextExtractor();
var document = await extractor.ExtractAsync(args[1]);
if (string.Equals(args[0], "import", StringComparison.OrdinalIgnoreCase) && args.Length == 2)
{
    var importer = new ScheduleImportService(
        extractor,
        [new CreditSchedulePdfParser(), new StudentSchedulePdfParser()]);
    var result = await importer.ImportAsync(args[1]);
    var importPayload = new
    {
        result.ParserId,
        result.DocumentHash,
        EventCount = result.Events.Count,
        result.RequiresReview,
        ElapsedMilliseconds = result.Elapsed.TotalMilliseconds,
        TypeCounts = result.Events.GroupBy(item => item.Type).ToDictionary(group => group.Key, group => group.Count()),
        result.Issues,
        Events = result.Events.Select(item => new
        {
            item.CourseName,
            item.CourseCode,
            item.Start,
            item.End,
            item.Type,
            item.Room,
            item.Lecturer,
            item.Group,
            item.Confidence,
            item.SourcePage
        })
    };
    Console.WriteLine(JsonSerializer.Serialize(importPayload, new JsonSerializerOptions { WriteIndented = true }));
    return result.Issues.Any(issue => issue.Severity == IuhSchedule.Core.Importing.ImportIssueSeverity.Error) ? 1 : 0;
}

if (string.Equals(args[0], "words", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length != 3 || !int.TryParse(args[2], out var pageNumber))
    {
        PrintUsage();
        return 2;
    }

    var page = document.Pages.SingleOrDefault(item => item.PageNumber == pageNumber);
    if (page is null)
    {
        Console.Error.WriteLine($"Không có trang {pageNumber}.");
        return 2;
    }

    foreach (var word in page.Words.OrderByDescending(item => item.Top).ThenBy(item => item.Left))
    {
        Console.WriteLine($"{word.Top,8:F2} {word.Left,8:F2} {word.Right,8:F2}  {word.Text}");
    }

    return 0;
}

if (!string.Equals(args[0], "extract", StringComparison.OrdinalIgnoreCase) || args.Length != 2)
{
    PrintUsage();
    return 2;
}

var payload = new
{
    document.FileName,
    document.Sha256,
    Pages = document.Pages.Select(page => new { page.PageNumber, page.Text, WordCount = page.Words.Count })
};

Console.WriteLine(JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
return 0;

static void PrintUsage()
{
    Console.Error.WriteLine("Cách dùng:");
    Console.Error.WriteLine("  IuhSchedule.Cli extract <file.pdf>");
    Console.Error.WriteLine("  IuhSchedule.Cli import <file.pdf>");
    Console.Error.WriteLine("  IuhSchedule.Cli words <file.pdf> <trang>");
}
