using PdfSharp.Pdf.IO;
using UglyToad.PdfPig;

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
                Unreadable = unreadable,
                Number = p.Number,
                Width = (float)p.Width,
                Height = (float)p.Height,
                Letters = letters,
                ReadImages = options.Ocr == OcrMode.Always || options.Ocr == OcrMode.Auto && (pictures || unreadable.Count > 0 || letters.Count(PageText.IsVisible) < 10),
            };
        }).ToList();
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
