using System.Text;
using PdfSharp.Drawing;
using PdfSharp.Pdf.IO;
using SkiaSharp;

namespace PdfTranslator;

/// <summary>Puts the new text layer on the pages and saves the file.</summary>
static class DocumentWriter
{
    /// <param name="overlay">a PDF with one page of new text for each translated page</param>
    public static void Save(byte[] stripped, MemoryStream overlay, List<PageWork> pages, Dictionary<string, string> titles, string output)
    {
        using var doc = PdfReader.Open(new MemoryStream(stripped), PdfDocumentOpenMode.Modify);
        doc.Options.CompressContentStreams = true;
        overlay.Position = 0;
        using var form = XPdfForm.FromStream(FontSubset.Apply(overlay));
        for (int i = 0; i < pages.Count; i++)
        {
            form.PageNumber = i + 1;
            var page = doc.Pages[pages[i].Number - 1];
            // The overlay is in displayed coordinates. PDFsharp draws relative to an unrotated media box.
            if (page.Elements.ContainsKey("/CropBox"))
            {
                var crop = page.CropBox;
                page.Elements.Remove("/CropBox");
                page.MediaBox = crop;
            }
            int rotate = ((page.Rotate % 360) + 360) % 360;
            page.Rotate = 0;
            using (var g = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append))
            {
                double w = page.MediaBox.Width, h = page.MediaBox.Height;
                g.TranslateTransform(page.MediaBox.X1, -page.MediaBox.Y1);
                if (rotate == 90) g.MultiplyTransform(new XMatrix(0, -1, 1, 0, 0, h));
                else if (rotate == 180) g.MultiplyTransform(new XMatrix(-1, 0, 0, -1, w, h));
                else if (rotate == 270) g.MultiplyTransform(new XMatrix(0, 1, -1, 0, w, 0));
                g.DrawImage(form, 0, 0, pages[i].Width, pages[i].Height);
            }
            page.Rotate = rotate;
            DrawFormulas(page, pages[i]);
            MoveLinks(page, pages[i]);
        }
        Bookmarks.Rename(doc, titles);
        doc.Save(output);
    }

    /// Shows the page's own drawing of a formula at its new place, cut to the formula.
    static void DrawFormulas(PdfSharp.Pdf.PdfPage page, PageWork p)
    {
        if (p.Marks.Formulas.Count == 0) return;
        var content = new StringBuilder();
        foreach (var (formula, x, baseline, scale) in p.Marks.Formulas)
        {
            var (from, to) = (p.Frame.ToFile(formula.Box.Left, formula.Baseline), p.Frame.ToFile(x, baseline));
            var clip = p.Frame.ToFile(SKRect.Inflate(formula.Box, 0.6f, 0.3f));
            content.Append(FormattableString.Invariant($"q {scale:0.####} 0 0 {scale:0.####} {to.X - scale * from.X:0.###} {to.Y - scale * from.Y:0.###} cm {clip.X1:0.##} {clip.Y1:0.##} {clip.Width:0.##} {clip.Height:0.##} re W n /TrMath{p.Number} Do Q\n"));
        }
        page.Contents.AppendContent().CreateStream(Encoding.Latin1.GetBytes(content.ToString()));
    }

    static void MoveLinks(PdfSharp.Pdf.PdfPage page, PageWork p)
    {
        foreach (var link in p.Links.GroupBy(l => l.Id))
        {
            var places = p.Marks.Links.Where(l => l.Link == link.Key).Select(l => l.Rect).GroupBy(r => MathF.Round(r.Top)).Select(g => g.Aggregate(SKRect.Union)).ToList();
            var parts = link.ToList();
            for (int i = 0; i < parts.Count && places.Count > 0; i++)
            {
                // Fewer clickable areas than lines: the last one covers the rest.
                var place = i == parts.Count - 1 && places.Count > i ? places.Skip(i).Aggregate(SKRect.Union) : places[Math.Min(i, places.Count - 1)];
                var annotation = page.Elements.GetArray("/Annots")!.Elements.GetDictionary(parts[i].Annotation)!;
                annotation.Elements.SetRectangle("/Rect", p.Frame.ToFile(place));
                annotation.Elements.Remove("/QuadPoints");
            }
        }
    }
}
