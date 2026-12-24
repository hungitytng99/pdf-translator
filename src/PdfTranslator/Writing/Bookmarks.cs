using PdfSharp.Pdf.IO;

namespace PdfTranslator;

/// <summary>The bookmarks and the title of the document. They are not on any page.</summary>
static class Bookmarks
{
    public static async Task<Dictionary<string, string>> TranslateAsync(ModelTranslator model, byte[] source, CancellationToken ct)
    {
        List<string> titles;
        using (var doc = PdfReader.Open(new MemoryStream(source), PdfDocumentOpenMode.Modify))
            titles = All(doc).Select(b => b.Elements.GetString("/Title")).Prepend(doc.Info.Title).Where(t => t.Any(char.IsLetter)).Distinct().ToList();
        // A lone document title is mostly a file name.
        if (titles.Count < 2) return [];
        return (await model.TranslateTitlesAsync(titles, ct)).Titles.Where(t => t.I >= 0 && t.I < titles.Count && !string.IsNullOrWhiteSpace(t.T))
            .DistinctBy(t => t.I).ToDictionary(t => titles[t.I], t => t.T.Replace("\u200B", ""));
    }

    public static void Rename(PdfSharp.Pdf.PdfDocument doc, Dictionary<string, string> titles)
    {
        foreach (var b in All(doc))
            if (titles.TryGetValue(b.Elements.GetString("/Title"), out string? title)) b.Elements["/Title"] = new PdfSharp.Pdf.PdfString(title, PdfSharp.Pdf.PdfStringEncoding.Unicode);
        if (titles.TryGetValue(doc.Info.Title, out string? name)) doc.Info.Title = name;
    }

    static IEnumerable<PdfSharp.Pdf.PdfDictionary> All(PdfSharp.Pdf.PdfDocument doc)
    {
        var seen = new HashSet<PdfSharp.Pdf.PdfDictionary>();
        var open = new Stack<PdfSharp.Pdf.PdfDictionary?>([doc.Internals.Catalog.Elements.GetDictionary("/Outlines")?.Elements.GetDictionary("/First")]);
        while (open.TryPop(out var item))
        {
            if (item is null || !seen.Add(item)) continue;
            open.Push(item.Elements.GetDictionary("/Next"));
            open.Push(item.Elements.GetDictionary("/First"));
            yield return item;
        }
    }
}
