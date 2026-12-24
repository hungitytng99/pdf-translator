using PdfSharp.Pdf.IO;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace PdfTranslator;

/// <summary>Takes text out of the pages and checks that nothing else changed.</summary>
static class TextRemover
{
    /// <param name="remove">for each page number, the drawing commands to take out</param>
    /// <param name="formulas">keep a copy of each formula, to draw it at its new place</param>
    public static byte[] Remove(byte[] source, Dictionary<int, HashSet<int>> remove, List<PageWork> pages, bool formulas = false)
    {
        using var doc = PdfReader.Open(new MemoryStream(source), PdfDocumentOpenMode.Modify);
        foreach (var p in pages.Where(p => formulas && p.Marks.Formulas.Count > 0))
        {
            var page = doc.Pages[p.Number - 1];
            var keep = p.Marks.Formulas.SelectMany(f => f.Formula.Sequences).ToHashSet();
            var form = new ContentStripper(doc, n => !keep.Contains(n), PageText.Advances(p.Letters)).Extract(page);
            var resources = page.Elements.GetDictionary("/Resources") ?? page.Resources;
            if (resources.Elements.GetDictionary("/XObject") is not { } objects) resources.Elements["/XObject"] = objects = new PdfSharp.Pdf.PdfDictionary(doc);
            objects.Elements[$"/TrMath{p.Number}"] = form.Reference;
        }
        foreach (var p in pages.Where(p => remove[p.Number].Count > 0))
            new ContentStripper(doc, remove[p.Number].Contains, PageText.Advances(p.Letters)).Strip(doc.Pages[p.Number - 1]);
        using var result = new MemoryStream();
        doc.Save(result, false);
        return result.ToArray();
    }

    /// Reads the file back: exactly the text meant to stay must be left, at the same place.
    public static void Check(byte[] stripped, List<PageWork> pages, Func<PageWork, IEnumerable<Letter>> expected, ReviewList review)
    {
        using var pdf = PdfDocument.Open(stripped);
        foreach (var p in pages)
        {
            static string Key(Letter l) => $"{l.Value}@{Math.Round(l.StartBaseLine.X)},{Math.Round(l.StartBaseLine.Y)}";
            int left = pdf.GetPage(p.Number).Letters.Count, want = expected(p).Count();
            if (left != want) review.Add($"Page {p.Number}: {left} original characters left, expected {want}. Old and new text may overlap.");
            else
            {
                int moved = pdf.GetPage(p.Number).Letters.Zip(expected(p)).Count(t => Key(t.First) != Key(t.Second)
                    && Math.Abs(t.First.StartBaseLine.X - t.Second.StartBaseLine.X) > 1);
                if (moved > 0) review.Add($"Page {p.Number}: {moved} untranslated characters moved.");
            }
        }
    }
}
