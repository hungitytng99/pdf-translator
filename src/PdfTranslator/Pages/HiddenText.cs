using SkiaSharp;
using UglyToad.PdfPig.Content;

namespace PdfTranslator;

/// <summary>
/// Finds text that is in the file but cannot be seen: covered by a shape, cropped away, transparent, or lying under WordArt.
/// Translating it would bring it to the front. The test is visual: when removing a piece of text changes no pixel, it was not visible.
/// Pieces that overlap are removed in different rounds, so each is judged on its own.
/// </summary>
static class HiddenText
{
    public sealed record Piece(int Sequence, string Text, SKRect Box, List<SKRect> Letters);

    public static List<List<Piece>> Rounds(IEnumerable<Letter> letters, float pageHeight)
    {
        var rounds = new List<List<Piece>>();
        foreach (var group in letters.Where(l => PageText.IsVisible(l) && !string.IsNullOrWhiteSpace(l.Value)).GroupBy(l => l.TextSequence))
        {
            var boxes = group.Select(l => Box(l, pageHeight)).ToList();
            var piece = new Piece(group.Key, string.Concat(group.Select(l => l.Value)), boxes.Aggregate(SKRect.Union), boxes);
            var round = rounds.Find(r => r.All(o => !Overlap(o.Box, piece.Box) || Twin(o, piece)));
            if (round is null) rounds.Add(round = []);
            round.Add(piece);
        }
        return rounds;
    }

    /// The pixels of a page picture. One copy per picture: asking the bitmap for each pixel is slow.
    public sealed record Picture(SKColor[] Pixels, int Width, int Height) : IDisposable
    {
        public Picture(SKBitmap b) : this(Raster.Read(b), b.Width, b.Height) { }
        public SKColor GetPixel(int x, int y) => Pixels[y * Width + x];
        /// Hands the pixels on to the next picture. This one must not be used afterwards.
        public void Dispose() => Raster.HandOn(Pixels);
    }

    /// Number of letters that can be seen.
    public static int Seen(Piece piece, Picture original, Picture without, float scale) =>
        piece.Letters.Count(b => Changed(original, without, b, scale));

    /// Only a strip of the text shows, because a shape cuts through it. Such a remnant is part of the drawing, not something to read.
    public static bool Sliced(Piece piece, Picture original, Picture without, float scale)
    {
        var letters = piece.Text.Where(char.IsLetter).ToList();
        if (letters.Count < 2 || piece.Box.Width < piece.Box.Height) return false; // upright text has its extent the other way
        bool cjk = letters.Count(c => c >= 0x2E80 && c != 'ー' && c != '一') > letters.Count / 2;
        int left = Math.Max(0, (int)(piece.Box.Left * scale)), right = Math.Min(original.Width, (int)MathF.Ceiling(piece.Box.Right * scale));
        int top = Math.Max(0, (int)(piece.Box.Top * scale)), bottom = Math.Min(original.Height, (int)MathF.Ceiling(piece.Box.Bottom * scale)), first = -1, last = -1;
        for (int y = top; y < bottom; y++)
            for (int x = left; x < right; x++)
                if (original.GetPixel(x, y) != without.GetPixel(x, y)) { if (first < 0) first = y; last = y; break; }
        return first >= 0 && last - first + 1 < (cjk ? 0.6f : 0.4f) * piece.Letters.Max(b => b.Height) * scale;
    }

    public static bool Same(SKBitmap a, SKBitmap b) => a.GetPixelSpan().SequenceEqual(b.GetPixelSpan());

    static bool Changed(Picture a, Picture b, SKRect box, float scale)
    {
        int left = Math.Max(0, (int)(box.Left * scale)), right = Math.Min(a.Width, (int)MathF.Ceiling(box.Right * scale));
        int top = Math.Max(0, (int)(box.Top * scale)), bottom = Math.Min(a.Height, (int)MathF.Ceiling(box.Bottom * scale));
        int changed = 0, enough = Math.Max(2, (right - left) * (bottom - top) / 200);
        for (int y = top; y < bottom; y++)
            for (int x = left; x < right; x++)
            {
                SKColor p = a.GetPixel(x, y), q = b.GetPixel(x, y);
                if (Math.Max(Math.Abs(p.Red - q.Red), Math.Max(Math.Abs(p.Green - q.Green), Math.Abs(p.Blue - q.Blue))) > 12 && ++changed >= enough) return true;
            }
        return false;
    }

    static SKRect Box(Letter l, float pageHeight)
    {
        float x1 = (float)l.StartBaseLine.X, y1 = pageHeight - (float)l.StartBaseLine.Y, x2 = (float)l.EndBaseLine.X, y2 = pageHeight - (float)l.EndBaseLine.Y;
        float length = MathF.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1)), size = (float)l.PointSize;
        if (length < 0.01f) return new(x1, y1 - size, x1 + size * 0.5f, y1 + 0.2f * size);
        float ux = (x2 - x1) / length * size, uy = (y2 - y1) / length * size; // "up" from the baseline is (uy, -ux)
        float[] xs = [x1 + 0.85f * uy, x2 + 0.85f * uy, x1 - 0.2f * uy, x2 - 0.2f * uy], ys = [y1 - 0.85f * ux, y2 - 0.85f * ux, y1 + 0.2f * ux, y2 + 0.2f * ux];
        return new(xs.Min(), ys.Min(), xs.Max(), ys.Max());
    }

    static bool Overlap(SKRect a, SKRect b)
    {
        float w = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left), h = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
        return w > 0.3f && h > 0.3f;
    }

    /// Fake bold draws the same text twice: removing only one copy would change nothing.
    static bool Twin(Piece a, Piece b) => a.Text == b.Text && Math.Abs(a.Box.Left - b.Box.Left) < 0.12f * a.Box.Height && Math.Abs(a.Box.Top - b.Box.Top) < 0.12f * a.Box.Height;
}
