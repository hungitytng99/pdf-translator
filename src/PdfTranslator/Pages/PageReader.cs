using PdfSharp.Pdf.IO;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;

namespace PdfTranslator;

/// <summary>Letters, links and size of the pages to translate, and whether their pictures have to be read.</summary>
static class PageReader
{
    public static List<PageWork> Read(byte[] source, TranslateOptions options)
    {
        using var pdf = PdfDocument.Open(source);
        using var file = PdfReader.Open(new MemoryStream(source), PdfDocumentOpenMode.Modify);
        return pdf.GetPages().Where(p => options.Pages?.Contains(p.Number) ?? true).Select(p =>
        {
            var letters = p.Letters.ToList();
            double area = p.Width * p.Height;
            // Small pictures are nearly always icons and logos.
            bool pictures = p.GetImages().Any(i => i.BoundingBox.Width * i.BoundingBox.Height > 0.03 * area);
            var unreadable = options.Ocr == OcrMode.Never ? [] : PageText.Unreadable(letters);
            var frame = PageFrame.Of(file.Pages[p.Number - 1]);
            return new PageWork
            {
                Frame = frame,
                Links = ReadLinks(file.Pages[p.Number - 1], frame),
                Notes = LeftOut(file.Pages[p.Number - 1], letters),
                OldLayer = letters.Any(l => l.RenderingMode == TextRenderingMode.Neither && char.IsLetter(l.Value, 0)),
                Unreadable = unreadable,
                Number = p.Number,
                Width = (float)p.Width,
                Height = (float)p.Height,
                Letters = letters,
                ReadImages = options.Ocr == OcrMode.Always || options.Ocr == OcrMode.Auto && (pictures || unreadable.Count > 0 || letters.Count(PageText.IsVisible) < 10),
            };
        }).ToList();
    }

    /// Text that a reader sees or can call up, but that is not part of the page's own text: it is not translated.
    static List<string> LeftOut(PdfSharp.Pdf.PdfPage page, List<UglyToad.PdfPig.Content.Letter> letters)
    {
        static string Text(PdfSharp.Pdf.PdfDictionary? d, string key)
        {
            var value = d?.Elements[key];
            if (value is PdfSharp.Pdf.Advanced.PdfReference r) value = r.Value;
            return value is PdfSharp.Pdf.PdfString s ? s.Value.Trim() : "";
        }
        int fields = 0, comments = 0;
        var annotations = page.Elements.GetArray("/Annots");
        for (int i = 0; i < (annotations?.Elements.Count ?? 0); i++)
        {
            if (annotations!.Elements.GetDictionary(i) is not { } a) continue;
            string type = a.Elements.GetName("/Subtype");
            if (type == "/Widget")
            {
                if (Text(a, "/V").Length > 0 || Text(a.Elements.GetDictionary("/Parent"), "/V").Length > 0 || Text(a.Elements.GetDictionary("/MK"), "/CA").Length > 0) fields++;
            }
            else if (type is not ("/Link" or "/Popup") && Text(a, "/Contents").Any(char.IsLetter)) comments++;
        }
        var notes = new List<string>();
        static string Count(int n, string one) => n == 1 ? $"1 {one}" : $"{n} {one}s";
        if (fields + comments > 0)
            notes.Add($"{string.Join(" and ", new[] { fields > 0 ? Count(fields, "form field") : "", comments > 0 ? Count(comments, "comment") : "" }.Where(s => s.Length > 0))} with text: not translated");
        string mask = string.Concat(letters.Where(l => l.RenderingMode == TextRenderingMode.NeitherClip).Select(l => l.Value)).Trim();
        if (mask.Any(char.IsLetter)) notes.Add($"\"{(mask.Length > 60 ? mask[..60] + "…" : mask)}\" is text that cuts a shape out of a picture: left as it is");
        return notes;
    }

    static List<PageLink> ReadLinks(PdfSharp.Pdf.PdfPage page, PageFrame frame)
    {
        var links = new List<PageLink>();
        string last = "";
        var annotations = page.Elements.GetArray("/Annots");
        for (int i = 0; i < (annotations?.Elements.Count ?? 0); i++)
        {
            if (annotations!.Elements.GetDictionary(i) is not { } a || a.Elements.GetName("/Subtype") != "/Link") continue;
            var action = a.Elements.GetDictionary("/A");
            string target = action?.Elements.GetString("/URI") is { Length: > 0 } uri ? uri : (action?.Elements.GetValue("/D") ?? a.Elements.GetValue("/Dest"))?.ToString() ?? $"#{i}";
            links.Add(new(i, frame.ToPage(a.Elements.GetRectangle("/Rect")), links.Count > 0 && target == last ? links[^1].Id : i + 1));
            last = target;
        }
        return links;
    }
}
