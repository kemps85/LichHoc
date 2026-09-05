using System.Diagnostics;
using System.Security.Cryptography;
using IuhSchedule.Core.Importing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;

namespace IuhSchedule.Infrastructure.Pdf;

public sealed record PdfExtractionLimits(
    long MaxFileBytes = 50L * 1024L * 1024L,
    int MaxPages = 1000,
    int MaxWordsPerPage = 20_000,
    long MaxTotalWords = 2_000_000);

public sealed class PdfTextExtractor
    : IPdfTextExtractor
{
    private readonly PdfExtractionLimits _limits;

    public PdfTextExtractor(PdfExtractionLimits? limits = null)
    {
        _limits = limits ?? new PdfExtractionLimits();
        if (_limits.MaxFileBytes <= 0 || _limits.MaxPages <= 0 || _limits.MaxWordsPerPage <= 0 || _limits.MaxTotalWords <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limits), "Giới hạn PDF phải lớn hơn 0.");
        }
    }

    public async Task<RawScheduleDocument> ExtractAsync(
        string pdfPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pdfPath);
        var fullPath = Path.GetFullPath(pdfPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("Không tìm thấy file PDF.", fullPath);
        }

        var fileInfo = new FileInfo(fullPath);
        if (fileInfo.Length > _limits.MaxFileBytes)
        {
            throw new InvalidDataException($"PDF vượt giới hạn {_limits.MaxFileBytes / (1024 * 1024)} MB.");
        }

        var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        if (bytes.LongLength > _limits.MaxFileBytes)
        {
            throw new InvalidDataException($"PDF vượt giới hạn {_limits.MaxFileBytes / (1024 * 1024)} MB.");
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return await Task.Run(() => ExtractCore(fullPath, hash, bytes, _limits, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    private static RawScheduleDocument ExtractCore(
        string fullPath,
        string hash,
        byte[] bytes,
        PdfExtractionLimits limits,
        CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var document = PdfDocument.Open(stream);
        if (document.NumberOfPages > limits.MaxPages)
        {
            throw new InvalidDataException($"PDF có quá nhiều trang (tối đa {limits.MaxPages}).");
        }

        var pages = new List<RawDocumentPage>(document.NumberOfPages);
        long totalWords = 0;
        foreach (var page in document.GetPages())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var words = page.GetWords(NearestNeighbourWordExtractor.Instance)
                .Select(word => new DocumentWord(
                    word.Text,
                    page.Number,
                    word.BoundingBox.Left,
                    word.BoundingBox.Bottom,
                    word.BoundingBox.Right,
                    word.BoundingBox.Top))
                .ToArray();
            if (words.Length > limits.MaxWordsPerPage)
            {
                throw new InvalidDataException($"PDF có quá nhiều từ ở trang {page.Number} (tối đa {limits.MaxWordsPerPage}).");
            }

            totalWords += words.Length;
            if (totalWords > limits.MaxTotalWords)
            {
                throw new InvalidDataException($"PDF có quá nhiều từ (tối đa {limits.MaxTotalWords}).");
            }
            pages.Add(new RawDocumentPage(page.Number, BuildReadingOrderText(words), words));
        }

        return new RawScheduleDocument(Path.GetFileName(fullPath), fullPath, hash, pages)
        {
            SnapshotBytes = bytes
        };
    }

    private static string BuildReadingOrderText(IReadOnlyList<DocumentWord> words)
    {
        const double lineTolerance = 3.5d;
        var lines = new List<List<DocumentWord>>();
        foreach (var word in words.OrderByDescending(item => item.Top).ThenBy(item => item.Left))
        {
            var line = lines.FirstOrDefault(existing => Math.Abs(existing[0].Top - word.Top) <= lineTolerance);
            if (line is null)
            {
                line = [];
                lines.Add(line);
            }

            line.Add(word);
        }

        return string.Join(Environment.NewLine, lines
            .OrderByDescending(line => line.Average(word => word.Top))
            .Select(line => string.Join(' ', line.OrderBy(word => word.Left).Select(word => word.Text))));
    }

}
