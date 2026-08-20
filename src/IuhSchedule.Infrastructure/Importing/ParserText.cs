using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using IuhSchedule.Core.Importing;
using IuhSchedule.Core.Models;

namespace IuhSchedule.Infrastructure.Importing;

internal static partial class ParserText
{
    [GeneratedRegex("^\\d{1,2}/\\d{1,2}/\\d{4}$", RegexOptions.CultureInvariant)]
    private static partial Regex DateRegex();

    [GeneratedRegex("^\\s*\\d+\\)\\s*", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingDurationFragmentRegex();

    public static string Normalize(string value)
    {
        var decomposed = value.Trim().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(char.ToLowerInvariant(character));
            }
        }

        return string.Join(' ', builder.ToString().Normalize(NormalizationForm.FormC)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    public static bool TryParseDate(string value, out DateOnly date)
    {
        date = default;
        if (!DateRegex().IsMatch(value.Trim()))
        {
            return false;
        }

        return DateOnly.TryParseExact(
            value.Trim(),
            ["d/M/yyyy", "dd/M/yyyy", "d/MM/yyyy", "dd/MM/yyyy"],
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out date);
    }

    public static string JoinWords(IEnumerable<DocumentWord> words)
    {
        const double lineTolerance = 3.5d;
        var lines = new List<List<DocumentWord>>();
        foreach (var word in words.Where(item => !string.IsNullOrWhiteSpace(item.Text))
                     .OrderByDescending(item => item.Top).ThenBy(item => item.Left))
        {
            var line = lines.FirstOrDefault(existing => Math.Abs(existing[0].Top - word.Top) <= lineTolerance);
            if (line is null)
            {
                line = [];
                lines.Add(line);
            }

            line.Add(word);
        }

        return string.Join(' ', lines.OrderByDescending(line => line.Average(item => item.Top))
            .SelectMany(line => line.OrderBy(item => item.Left))
            .Select(item => item.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text)))
            .Replace(" - ", "-", StringComparison.Ordinal)
            .Trim(' ', '-');
    }

    public static ScheduleEventType Classify(string text)
    {
        var normalized = Normalize(text);
        if (normalized.Contains("thi giua ky", StringComparison.Ordinal)
            || normalized.Contains("thi cuoi ky", StringComparison.Ordinal)
            || normalized.Contains("thi ket thuc", StringComparison.Ordinal)
            || normalized.Contains("kiem tra", StringComparison.Ordinal))
        {
            return ScheduleEventType.Exam;
        }

        if (normalized.Contains("truc tuyen", StringComparison.Ordinal)
            || normalized.Contains("online", StringComparison.Ordinal))
        {
            return ScheduleEventType.Online;
        }

        if (normalized.Contains("thuc hanh", StringComparison.Ordinal)
            || normalized.Contains("thi nghiem", StringComparison.Ordinal))
        {
            return ScheduleEventType.Practice;
        }

        return ScheduleEventType.Regular;
    }

    public static string CleanCourseName(string value)
    {
        value = LeadingDurationFragmentRegex().Replace(value, string.Empty);
        var marker = value.IndexOf('(');
        var result = marker >= 0 ? value[..marker] : value;
        return string.Join(' ', result.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim(' ', '-');
    }

    public static string CleanRoom(string value)
    {
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var room = parts.FirstOrDefault(part => !part.StartsWith('(')) ?? string.Empty;
        var campus = parts.FirstOrDefault(part => part.Contains("CLC", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(campus))
        {
            return room.Trim('(', ')');
        }

        return $"{room.Trim('(', ')')} (CLC)".Trim();
    }
}
