using System.Text.Json;
using IuhSchedule.Core.Importing;
using IuhSchedule.Infrastructure.Importing;
using IuhSchedule.Infrastructure.Pdf;
using IuhSchedule.Infrastructure.Persistence;

Console.OutputEncoding = System.Text.Encoding.UTF8;
using var cancellation = new CancellationTokenSource();
ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};
Console.CancelKeyPress += cancelHandler;
try
{
    return await RunAsync(args, new JsonSerializerOptions { WriteIndented = true }, cancellation.Token);
}
finally
{
    Console.CancelKeyPress -= cancelHandler;
}

static async Task<int> RunAsync(string[] args, JsonSerializerOptions jsonOptions, CancellationToken cancellationToken)
{
    try
    {
        if (args.Length >= 2 && string.Equals(args[0], "backup", StringComparison.OrdinalIgnoreCase))
        {
            var dataRoot = ParseDataRootOptions(args, startIndex: 2, requireConfirmation: false, out _);
            var service = new UserDataBackupService(dataRoot);
            var path = await service.CreateBackupAsync(args[1], cancellationToken);
            var preview = await UserDataBackupService.ValidateBackupAsync(path, cancellationToken);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                BackupPath = path,
                DataRoot = dataRoot,
                preview.ArchiveSha256,
                EntryCount = preview.Entries.Count,
                preview.TotalBytes
            }, jsonOptions));
            return 0;
        }

        if (args.Length >= 2 && string.Equals(args[0], "restore-preview", StringComparison.OrdinalIgnoreCase))
        {
            var dataRoot = ParseDataRootOptions(args, startIndex: 2, requireConfirmation: false, out _);
            var service = new UserDataBackupService(dataRoot);
            var preview = await service.PreviewRestoreAsync(args[1], cancellationToken);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                preview.BackupPath,
                preview.SourceDataRoot,
                preview.TargetDataRoot,
                preview.ArchiveSha256,
                EntryCount = preview.Entries.Count,
                preview.TotalBytes
            }, jsonOptions));
            return 0;
        }

        if (args.Length >= 2 && string.Equals(args[0], "restore", StringComparison.OrdinalIgnoreCase))
        {
            var dataRoot = ParseDataRootOptions(args, startIndex: 2, requireConfirmation: true, out var confirmed);
            var service = new UserDataBackupService(dataRoot);
            var preview = await service.PreviewRestoreAsync(args[1], cancellationToken);
            var result = await service.RestoreAsync(preview, confirmed, cancellationToken);
            Console.WriteLine(JsonSerializer.Serialize(result, jsonOptions));
            return 0;
        }

        if (args.Length == 2 && string.Equals(args[0], "import", StringComparison.OrdinalIgnoreCase))
        {
            var extractor = new PdfTextExtractor();
            var importer = new ScheduleImportService(extractor, ScheduleParserCatalog.CreateDefault());
            var result = await importer.ImportAsync(args[1], cancellationToken);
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
            Console.WriteLine(JsonSerializer.Serialize(importPayload, jsonOptions));
            return result.Issues.Any(issue => issue.Severity == ImportIssueSeverity.Error) ? 1 : 0;
        }

        if (args.Length == 3 && string.Equals(args[0], "words", StringComparison.OrdinalIgnoreCase))
        {
            if (!int.TryParse(args[2], out var pageNumber) || pageNumber <= 0)
            {
                PrintUsage("Số trang phải là số nguyên dương.");
                return 2;
            }

            var extractor = new PdfTextExtractor();
            var document = await extractor.ExtractAsync(args[1], cancellationToken);
            var page = document.Pages.SingleOrDefault(item => item.PageNumber == pageNumber);
            if (page is null)
            {
                throw new InvalidDataException($"Không có trang {pageNumber}.");
            }

            foreach (var word in page.Words.OrderByDescending(item => item.Top).ThenBy(item => item.Left))
            {
                Console.WriteLine($"{word.Top,8:F2} {word.Left,8:F2} {word.Right,8:F2}  {word.Text}");
            }

            return 0;
        }

        if (args.Length == 2 && string.Equals(args[0], "extract", StringComparison.OrdinalIgnoreCase))
        {
            var extractor = new PdfTextExtractor();
            var document = await extractor.ExtractAsync(args[1], cancellationToken);
            var payload = new
            {
                document.FileName,
                document.Sha256,
                Pages = document.Pages.Select(page => new { page.PageNumber, page.Text, WordCount = page.Words.Count })
            };
            Console.WriteLine(JsonSerializer.Serialize(payload, jsonOptions));
            return 0;
        }

        PrintUsage();
        return 2;
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("Đã hủy thao tác.");
        return 3;
    }
    catch (Exception exception) when (exception is ArgumentException or FileNotFoundException or InvalidDataException)
    {
        Console.Error.WriteLine($"Lỗi đầu vào: {exception.Message}");
        return 1;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"Lỗi xử lý PDF: {exception.Message}");
        return 1;
    }
}

static string ParseDataRootOptions(
    string[] args,
    int startIndex,
    bool requireConfirmation,
    out bool confirmed)
{
    confirmed = false;
    var forwarded = new List<string>();
    for (var index = startIndex; index < args.Length; index++)
    {
        if (requireConfirmation && string.Equals(args[index], "--confirm", StringComparison.OrdinalIgnoreCase))
        {
            confirmed = true;
            continue;
        }

        if (string.Equals(args[index], "--data-root", StringComparison.OrdinalIgnoreCase))
        {
            if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
            {
                throw new ArgumentException("--data-root cần một thư mục không rỗng.");
            }

            forwarded.Add(args[index]);
            forwarded.Add(args[++index]);
            continue;
        }

        throw new ArgumentException($"Tham số không hợp lệ: {args[index]}");
    }

    if (requireConfirmation && !confirmed)
    {
        throw new ArgumentException("restore cần --confirm sau khi người dùng đã xem preview.");
    }

    return AppStoragePaths.GetConfiguredDataDirectory(forwarded);
}

static void PrintUsage(string? error = null)
{
    if (!string.IsNullOrWhiteSpace(error)) Console.Error.WriteLine($"Lỗi tham số: {error}");
    Console.Error.WriteLine("Cách dùng:");
    Console.Error.WriteLine("  IuhSchedule.Cli extract <file.pdf>");
    Console.Error.WriteLine("  IuhSchedule.Cli import <file.pdf>");
    Console.Error.WriteLine("  IuhSchedule.Cli words <file.pdf> <trang>");
    Console.Error.WriteLine("  IuhSchedule.Cli backup <backup.iuhbackup> [--data-root <thư-mục>]");
    Console.Error.WriteLine("  IuhSchedule.Cli restore-preview <backup.iuhbackup> [--data-root <thư-mục>]");
    Console.Error.WriteLine("  IuhSchedule.Cli restore <backup.iuhbackup> --confirm [--data-root <thư-mục>]");
}
