namespace IuhSchedule.Core.Importing;

public sealed record DocumentWord(
    string Text,
    int PageNumber,
    double Left,
    double Bottom,
    double Right,
    double Top);

public sealed record RawDocumentPage(int PageNumber, string Text, IReadOnlyList<DocumentWord> Words);

public sealed record RawScheduleDocument(
    string FileName,
    string FullPath,
    string Sha256,
    IReadOnlyList<RawDocumentPage> Pages)
{
    /// <summary>
    /// Exact bytes used by the parser, when the extractor provides them.
    /// Callers can preserve this snapshot without reading a changed source
    /// file a second time.
    /// </summary>
    public byte[]? SnapshotBytes { get; init; }

    public string FullText => string.Join(Environment.NewLine, Pages.Select(page => page.Text));
}
