using PdfSharp.Drawing;
using SkiaSharp;
using UglyToad.PdfPig.Content;

namespace PdfTranslator;

/// <summary>One page on its way through the steps. Each step fills in what the next ones need.</summary>
sealed class PageWork
{
    public required int Number;
    public required float Width, Height;
    public required List<Letter> Letters;
    public required bool ReadImages;
    public HashSet<int> Hidden = [], Invisible = []; // mostly covered; not one letter visible
    public List<SKRect> Logos = [];
    public List<Line> Lines = [];
    public HashSet<int> Cut = []; // lines that are not offered for translation
    public List<TextStyle> Styles = [];
    /// The page without its text, as pixels. Set only while the page is read and while it is composed.
    public Raster Clean = null!;
    public TextReply Text = new([]);
    public ImageReply Images = new([]);
    public HashSet<int> Remove = [];
    public List<string> Notes = []; // text of the page that is left out, for the review list
    public bool OldLayer; // has text that is never drawn, like the text layer of a scan: it stays as it is
    public string? Failed; // why the model gave no usable reply for this page: it stays as it is
    public HashSet<int> Unreadable = []; // letters without a character code: their picture is read instead
    public required PageFrame Frame;
    public List<PageLink> Links = [];
    public string Before = "", After = ""; // text of the neighbouring pages when a sentence runs across
    public readonly TextLayout.Marks Marks = new();
}

/// <param name="Annotation">position in the page's list of annotations</param><param name="Id">the same for the pieces of one link over several lines</param>
sealed record PageLink(int Annotation, SKRect Box, int Id);

/// Converts between the page as displayed (points from the top left) and the coordinates inside the file.
readonly record struct PageFrame(double X, double Y, double Width, double Height, int Rotate)
{
    public static PageFrame Of(PdfSharp.Pdf.PdfPage page)
    {
        var box = page.Elements.ContainsKey("/CropBox") ? page.CropBox : page.MediaBox;
        return new(box.X1, box.Y1, box.Width, box.Height, ((page.Rotate % 360) + 360) % 360);
    }
    public (double X, double Y) ToFile(double x, double y) => Rotate switch
    {
        90 => (X + y, Y + x),
        180 => (X + Width - x, Y + y),
        270 => (X + Width - y, Y + Height - x),
        _ => (X + x, Y + Height - y),
    };
    public (double X, double Y) ToPage(double x, double y) => Rotate switch
    {
        90 => (y - Y, x - X),
        180 => (X + Width - x, y - Y),
        270 => (Y + Height - y, X + Width - x),
        _ => (x - X, Y + Height - y),
    };
    public PdfSharp.Pdf.PdfRectangle ToFile(SKRect r)
    {
        var (a, b) = (ToFile(r.Left, r.Top), ToFile(r.Right, r.Bottom));
        return new(new XPoint(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y)), new XPoint(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)));
    }
    public SKRect ToPage(PdfSharp.Pdf.PdfRectangle r)
    {
        var (a, b) = (ToPage(r.X1, r.Y1), ToPage(r.X2, r.Y2));
        return new((float)Math.Min(a.X, b.X), (float)Math.Min(a.Y, b.Y), (float)Math.Max(a.X, b.X), (float)Math.Max(a.Y, b.Y));
    }
}
