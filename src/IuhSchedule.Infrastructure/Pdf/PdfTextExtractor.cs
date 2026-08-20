using System.Diagnostics;
using System.Security.Cryptography;
using IuhSchedule.Core.Importing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;

namespace IuhSchedule.Infrastructure.Pdf;

public sealed class PdfTextExtractor : IPdfTextExtractor
{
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

        var hash = await ComputeSha256Async(fullPath, cancellationToken).ConfigureAwait(false);
        return await Task.Run(() => ExtractCore(fullPath, hash, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    private static RawScheduleDocument ExtractCore(string fullPath, string hash, CancellationToken cancellationToken)
    {
        using var document = PdfDocument.Open(fullPath);
        var pages = new List<RawDocumentPage>(document.NumberOfPages);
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
            pages.Add(new RawDocumentPage(page.Number, BuildReadingOrderText(words), words));
        }

        return new RawScheduleDocument(Path.GetFileName(fullPath), fullPath, hash, pages);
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

    private static async Task<string> ComputeSha256Async(string fullPath, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(fullPath);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }
}

