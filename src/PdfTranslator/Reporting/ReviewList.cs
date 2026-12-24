namespace PdfTranslator;

/// <summary>Places that a person should look at.</summary>
sealed class ReviewList
{
    readonly List<string> _items = [];
    public IReadOnlyList<string> Items => _items;

    public void Add(string problem) => _items.Add(problem);

    public void Add(int page, string text, string problem) =>
        Add($"Page {page}: \"{(text.Length > 60 ? text[..60] + "…" : text)}\" {problem}.");

    /// Writes the list next to the output, or removes the one of an earlier run when there is nothing to review.
    public async Task SaveAsync(string output, CancellationToken ct)
    {
        string file = output + ".review.txt";
        if (_items.Count > 0) await File.WriteAllLinesAsync(file, _items, ct);
        else File.Delete(file);
    }
}
