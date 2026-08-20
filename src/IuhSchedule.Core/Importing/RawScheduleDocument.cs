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
    public string FullText => string.Join(Environment.NewLine, Pages.Select(page => page.Text));
}

