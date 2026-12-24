using PDFtoImage;
using SkiaSharp;

namespace PdfTranslator;

static class PageRenderer
{
    static readonly object PdfiumLock = new(); // PDFium is not thread safe

    /// <summary>Tokens and cost of the last run. Also filled when TranslateAsync throws: finished calls are billed anyway.</summary>

    /// Fine enough to measure and erase text. Claude reads this size as it is; for other models the picture is made smaller before it is sent.
    public static SKBitmap Render(byte[] pdf, PageWork p)
    {
        static bool Fits(int w, int h)
        {
            int cols = (w + 27) / 28, rows = (h + 27) / 28;
            return Math.Max(cols, rows) * 28 <= 2576 && cols * rows <= 4784;
        }
        int width = 2576;
        while (!Fits(width, (int)MathF.Round(width * p.Height / p.Width))) width -= 4;
        lock (PdfiumLock)
            return Conversion.ToImage(pdf, new Index(p.Number - 1), null, new RenderOptions
            {
                Width = width,
                Height = (int)MathF.Round(width * p.Height / p.Width),
                WithAnnotations = true,
                WithFormFill = true,
            });
    }

    /// For the text layer the picture only shows what belongs together. The words themselves are sent as text.
    public static SKBitmap Smaller(SKBitmap page)
    {
        return page.Resize(new SKImageInfo(page.Width * 11 / 20, page.Height * 11 / 20), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
    }
}
