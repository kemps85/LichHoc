using IuhSchedule.Core.Importing;

namespace IuhSchedule.Infrastructure.Importing;

internal sealed record DetectedColumnLayout(IReadOnlyList<double> Starts)
{
    public int Count => Starts.Count;

    public IReadOnlyList<DocumentWord> GetColumn(IEnumerable<DocumentWord> words, int index)
    {
        var left = index == 0 ? double.NegativeInfinity : Starts[index] - 5d;
        var right = index + 1 >= Starts.Count ? double.PositiveInfinity : Starts[index + 1] - 5d;
        return words.Where(word => word.Left >= left && word.Left < right).ToArray();
    }
}
