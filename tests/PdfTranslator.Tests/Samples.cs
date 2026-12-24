using SkiaSharp;

namespace PdfTranslator.Tests;

/// Documents drawn for the tests, so the repository needs no real ones.
static class Samples
{
    public static readonly SKRect Banner = new(60, 250, 300, 290), Table = new(60, 330, 460, 390);

    /// English to French. The fake Claude keeps every line that is not listed here.
    public static readonly Dictionary<string, string> French = new()
    {
        ["Safety instructions"] = "Consignes de sécurité",
        ["Close the main valve before you open the cover."] = "Fermez la vanne principale avant d'ouvrir le capot.",
        ["Tighten all bolts to 25 Nm."] = "Serrez toutes les vis à 25 Nm.",
        ["Part"] = "Pièce",
        ["Quantity"] = "Quantité",
        ["Pump"] = "Pompe",
        ["Maintenance plan"] = "Plan d'entretien",
        ["Replace the filter every 6 months."] = "Remplacez le filtre tous les 6 mois.",
    };

    /// Page 1: heading, two sentences, a blue banner and a ruled table. Page 2: heading and one sentence.
    public static string Pdf(string folder)
    {
        string path = Path.Combine(folder, "manual.pdf");
        using var file = File.Create(path);
        using var pdf = SKDocument.CreatePdf(file);

        var c = pdf.BeginPage(595, 842);
        Text(c, "Safety instructions", 60, 90, 24, bold: true);
        Text(c, "Close the main valve before you open the cover.", 60, 150, 12);
        Text(c, "Tighten all bolts to 25 Nm.", 60, 200, 12);
        using (var fill = new SKPaint { Color = new SKColor(30, 90, 200) }) c.DrawRect(Banner, fill);
        using (var rule = new SKPaint { Color = SKColors.Black, StrokeWidth = 1, IsStroke = true })
        {
            c.DrawRect(Table, rule);
            c.DrawLine(Table.Left, 360, Table.Right, 360, rule);
            c.DrawLine(260, Table.Top, 260, Table.Bottom, rule);
        }
        Text(c, "Part", 70, 349, 12);
        Text(c, "Quantity", 270, 349, 12);
        Text(c, "Pump", 70, 379, 12);
        Text(c, "4", 270, 379, 12);
        pdf.EndPage();

        c = pdf.BeginPage(595, 842);
        Text(c, "Maintenance plan", 60, 90, 24, bold: true);
        Text(c, "Replace the filter every 6 months.", 60, 150, 12);
        pdf.EndPage();
        pdf.Close();
        return path;
    }

    /// A picture with one line of text, like a scan.
    public static string Picture(string folder, out SKRectI ink) => Picture(folder, null, SKColors.Black, out ink);

    /// <param name="background">what is behind the text. Null for white</param>
    public static string Picture(string folder, Action<SKCanvas>? background, SKColor color, out SKRectI ink, float size = 80)
    {
        using var words = new SKBitmap(1000, 600);
        using (var c = new SKCanvas(words))
        {
            c.Clear(SKColors.White);
            Text(c, "WARNING", 200, 300, size, bold: size > 40);
        }
        ink = Ink(words);
        using var bitmap = new SKBitmap(1000, 600);
        using (var c = new SKCanvas(bitmap))
        {
            c.Clear(SKColors.White);
            background?.Invoke(c);
            Text(c, "WARNING", 200, 300, size, bold: size > 40, color);
        }
        string path = Path.Combine(folder, "scan.png");
        using var file = File.Create(path);
        bitmap.Encode(file, SKEncodedImageFormat.Png, 100);
        return path;
    }

    /// A tall scan with a thousand small letters, and a red word near the top and near the bottom.
    public static string Scan(string folder)
    {
        using var bitmap = new SKBitmap(1200, 1700);
        using (var c = new SKCanvas(bitmap))
        {
            c.Clear(SKColors.White);
            Text(c, "WARNING", 100, 120, 40, bold: true, SKColors.Red);
            for (int row = 0; row < 32; row++) Text(c, "small print of a long page with many words in it", 100, 200 + 43 * row, 24);
            Text(c, "WARNING", 100, 1630, 40, bold: true, SKColors.Red);
        }
        string path = Path.Combine(folder, "scan.png");
        using var file = File.Create(path);
        bitmap.Encode(file, SKEncodedImageFormat.Png, 100);
        return path;
    }

    public static SKRectI Ink(SKBitmap b) => Ink(b, c => c.Red < 128);

    /// The rectangle around all pixels of a kind, empty when there are none.
    public static SKRectI Ink(SKBitmap b, Func<SKColor, bool> counts)
    {
        var r = new SKRectI(b.Width, b.Height, 0, 0);
        for (int y = 0; y < b.Height; y++)
            for (int x = 0; x < b.Width; x++)
                if (counts(b.GetPixel(x, y)))
                    r = new SKRectI(Math.Min(r.Left, x), Math.Min(r.Top, y), Math.Max(r.Right, x + 1), Math.Max(r.Bottom, y + 1));
        return r.Right == 0 ? SKRectI.Empty : r;
    }

    public static void Text(SKCanvas c, string text, float x, float y, float size, bool bold = false, SKColor? color = null)
    {
        string[] families = ["Arial", "Liberation Sans", "DejaVu Sans"];
        var face = families.Select(f => SKFontManager.Default.MatchFamily(f, bold ? SKFontStyle.Bold : SKFontStyle.Normal)).FirstOrDefault(f => f != null)
            ?? SKTypeface.Default;
        using var font = new SKFont(face, size);
        using var paint = new SKPaint { Color = color ?? SKColors.Black, IsAntialias = true };
        c.DrawText(text, x, y, SKTextAlign.Left, font, paint);
    }
}
