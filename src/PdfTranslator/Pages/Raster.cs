using SkiaSharp;

namespace PdfTranslator;

/// <summary>Pixel work on a rendered page: measuring free space, and lifting text off images.</summary>
sealed partial class Raster(SKBitmap bitmap, float scale) : IDisposable
{
    public SKBitmap Bitmap => bitmap;
    public float Scale => scale; // pixels per point

    readonly SKColor[] _pixels = Read(bitmap); // much faster than asking the bitmap each time
    int _released;

    // The pixels of a page are tens of megabytes. A new array for every page piles up faster than it is cleared away, so pages pass theirs on.
    static readonly System.Collections.Concurrent.ConcurrentBag<SKColor[]> Spare = [];

    /// The pixels of a picture, in an array that an earlier picture handed on where there is one.
    public static SKColor[] Read(SKBitmap bitmap)
    {
        int count = bitmap.Width * bitmap.Height;
        // In this form the memory of the bitmap already holds what its Pixels give, as long as nothing is transparent.
        if (!BitConverter.IsLittleEndian || bitmap.ColorType != SKColorType.Bgra8888 || bitmap.RowBytes != 4 * bitmap.Width) return bitmap.Pixels;
        if (!Spare.TryTake(out var pixels) || pixels.Length != count) pixels = new SKColor[count];
        System.Runtime.InteropServices.MemoryMarshal.Cast<byte, SKColor>(bitmap.GetPixelSpan())[..count].CopyTo(pixels);
        uint alpha = 0xFF000000;
        foreach (var c in pixels) alpha &= (uint)c;
        return alpha == 0xFF000000 ? pixels : bitmap.Pixels;
    }

    /// Hands the pixels on to the next page. The raster must not be used after this.
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0) HandOn(_pixels);
    }

    /// Keeps an array that is no longer used for the next picture.
    public static void HandOn(SKColor[] pixels)
    {
        if (Spare.Count < 2 * Environment.ProcessorCount) Spare.Add(pixels);
    }

    /// Gives back the memory that is kept for the next page.
    public static void Trim() => Spare.Clear();
    SKColor Pixel(int x, int y) => _pixels[y * bitmap.Width + x];

    public static int Distance(SKColor a, SKColor b) =>
        Math.Max(Math.Abs(a.Red - b.Red), Math.Max(Math.Abs(a.Green - b.Green), Math.Abs(a.Blue - b.Blue)));

    SKRectI Clip(SKRectI r)
    {
        r.Left = Math.Clamp(r.Left, 0, bitmap.Width - 1); r.Right = Math.Clamp(r.Right, r.Left + 1, bitmap.Width);
        r.Top = Math.Clamp(r.Top, 0, bitmap.Height - 1); r.Bottom = Math.Clamp(r.Bottom, r.Top + 1, bitmap.Height);
        return r;
    }
    SKRectI ToPixels(SKRect r) => Clip(new((int)(r.Left * scale), (int)(r.Top * scale),
        (int)MathF.Ceiling(r.Right * scale), (int)MathF.Ceiling(r.Bottom * scale)));

    /// Most common colour, and the share of pixels close to it.
    (SKColor Color, float Share) Background(SKRectI r)
    {
        // Colours are counted in 32 steps per channel; of each group the first colour seen stands for it.
        int[] counts = _counts ??= new int[1 << 15], groups = _groups ??= new int[1 << 15];
        var firsts = _firsts ??= new SKColor[1 << 15];
        int used = 0, total = (r.Bottom - r.Top) * (r.Right - r.Left);
        for (int y = r.Top; y < r.Bottom; y++)
            foreach (var c in _pixels.AsSpan(y * bitmap.Width + r.Left, r.Right - r.Left))
            {
                uint v = (uint)c; // alpha, red, green, blue
                int k = (int)(v >> 19 & 31) << 10 | (int)(v >> 11 & 31) << 5 | (int)(v >> 3 & 31);
                if (counts[k]++ == 0) (firsts[k], groups[used++]) = (c, k);
            }
        int most = groups[0];
        for (int i = 1; i < used; i++) if (counts[groups[i]] > counts[most]) most = groups[i];
        var mode = firsts[most];
        int close = 0;
        for (int i = 0; i < used; i++) if (Distance(firsts[groups[i]], mode) < 24) close += counts[groups[i]];
        for (int i = 0; i < used; i++) counts[groups[i]] = 0;
        return (mode, close / (float)total);
    }
    // Kept between calls, one set per thread: this is asked for every text of a page.
    [ThreadStatic] static int[]? _counts, _groups;
    [ThreadStatic] static SKColor[]? _firsts;

    /// A colour that changes evenly over an area, measured at some of its pixels. Null when they do not fit.
    Func<int, int, SKColor>? Gradient(SKRectI area, List<int> pixels)
    {
        if (pixels.Count < 50) return null;
        SKColor At(int i) => Pixel(area.Left + i % area.Width, area.Top + i / area.Width);
        var kept = pixels;
        Func<int, int, SKColor> shade = (_, _) => default;
        bool Fits(int i) => Distance(At(i), shade(i % area.Width, i / area.Width)) < 14;
        for (int round = 0; round < 3; round++) // the second and third time without table lines and other text
        {
            double n = kept.Count, mx = kept.Average(i => i % area.Width), my = kept.Average(i => i / area.Width), xx = 0, xy = 0, yy = 0;
            foreach (int i in kept)
            {
                double x = i % area.Width - mx, y = i / area.Width - my;
                xx += x * x; xy += x * y; yy += y * y;
            }
            double all = xx * yy - xy * xy;
            if (all < 1e-6 * xx * yy || all == 0) return null;
            Func<double, double, byte> Plane(Func<SKColor, byte> channel)
            {
                double mean = kept.Average(i => channel(At(i))), cx = 0, cy = 0;
                foreach (int i in kept)
                {
                    double c = channel(At(i)) - mean;
                    cx += c * (i % area.Width - mx); cy += c * (i / area.Width - my);
                }
                double a = (cx * yy - cy * xy) / all, b = (cy * xx - cx * xy) / all;
                return (x, y) => (byte)Math.Clamp(mean + a * (x - mx) + b * (y - my), 0, 255);
            }
            var (red, green, blue) = (Plane(c => c.Red), Plane(c => c.Green), Plane(c => c.Blue));
            shade = (x, y) => new(red(x, y), green(x, y), blue(x, y));
            kept = pixels.Where(Fits).ToList();
            if (kept.Count < 0.5f * pixels.Count) return null;
        }
        return kept.Count > 0.8f * pixels.Count ? shade : null;
    }

    static SKColor Average(IEnumerable<SKColor> colors)
    {
        var list = colors.ToList();
        return new((byte)list.Average(c => c.Red), (byte)list.Average(c => c.Green), (byte)list.Average(c => c.Blue));
    }

    /// The lowest or highest value within the radius, for every place of a row or column that has the whole radius on both sides.
    /// Each value is looked at once, however wide the radius is.
    static void Extremes(byte[] values, int start, int step, int count, int radius, byte[] result, bool highest, int[] queue)
    {
        int head = 0, tail = 0; // the queue holds places that can still be the lowest or highest of a window, best first
        for (int i = 0; i < count; i++)
        {
            byte v = values[start + i * step];
            while (tail > head && (highest ? values[start + queue[tail - 1] * step] <= v : values[start + queue[tail - 1] * step] >= v)) tail--;
            queue[tail++] = i;
            if (queue[head] < i - 2 * radius) head++;
            if (i >= 2 * radius) result[start + (i - radius) * step] = values[start + queue[head] * step];
        }
    }

    /// For every pixel: is any marked pixel within the radius, in a square around it.
    static bool[] Near(bool[] marked, int w, int h, int radius)
    {
        bool[] rows = new bool[w * h], near = new bool[w * h];
        var sum = new int[Math.Max(w, h) + 1];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++) sum[x + 1] = sum[x] + (marked[y * w + x] ? 1 : 0);
            for (int x = 0; x < w; x++) rows[y * w + x] = sum[Math.Min(w, x + radius + 1)] > sum[Math.Max(0, x - radius)];
        }
        for (int x = 0; x < w; x++)
        {
            for (int y = 0; y < h; y++) sum[y + 1] = sum[y] + (rows[y * w + x] ? 1 : 0);
            for (int y = 0; y < h; y++) near[y * w + x] = sum[Math.Min(h, y + radius + 1)] > sum[Math.Max(0, y - radius)];
        }
        return near;
    }

    /// Areas of one colour wider than the stroke of a letter, and for each pixel the area colour it belongs to, or -1.
    (List<SKColor> Levels, int[] Ground) FlatAreas(SKRectI r, int radius)
    {
        int w = r.Width, h = r.Height;
        SKColor At(int x, int y) => Pixel(r.Left + x, r.Top + y);
        // Uniform windows: the range of each channel within the radius, first along rows, then along columns.
        var uniform = new bool[w * h];
        Array.Fill(uniform, true);
        byte[] channel = new byte[w * h], low = new byte[w * h], high = new byte[w * h], lowest = new byte[w * h], highest = new byte[w * h];
        var queue = new int[Math.Max(w, h)];
        foreach (int shift in new[] { 16, 8, 0 })
        {
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++) channel[y * w + x] = (byte)((uint)At(x, y) >> shift);
            for (int y = 0; y < h; y++)
            {
                Extremes(channel, y * w, 1, w, radius, low, false, queue);
                Extremes(channel, y * w, 1, w, radius, high, true, queue);
            }
            for (int x = radius; x < w - radius; x++)
            {
                Extremes(low, x, w, h, radius, lowest, false, queue);
                Extremes(high, x, w, h, radius, highest, true, queue);
            }
            for (int y = radius; y < h - radius; y++)
                for (int x = radius; x < w - radius; x++)
                    if (uniform[y * w + x]) uniform[y * w + x] = highest[y * w + x] - lowest[y * w + x] < 14;
        }
        var flat = new List<(int X, int Y, SKColor C)>();
        for (int y = radius; y < h - radius; y++)
            for (int x = radius; x < w - radius; x++)
                if (uniform[y * w + x]) flat.Add((x, y, At(x, y)));
        var levels = new List<SKColor>();
        foreach (var g in flat.GroupBy(f => (f.C.Red >> 4, f.C.Green >> 4, f.C.Blue >> 4)).Where(g => g.Count() >= 6).OrderByDescending(g => g.Count()))
            if (levels.Count < 6 && levels.All(l => Distance(l, g.First().C) > 24)) levels.Add(g.First().C);

        var ground = new int[w * h];
        Array.Fill(ground, -1);
        if (levels.Count == 0) return (levels, ground);
        var open = new Queue<(int X, int Y, int L)>();
        void Mark(int x, int y, int l)
        {
            if (x < 0 || y < 0 || x >= w || y >= h || ground[y * w + x] >= 0 || Distance(At(x, y), levels[l]) >= 14) return;
            ground[y * w + x] = l;
            open.Enqueue((x, y, l));
        }
        foreach (var (x, y, c) in flat)
        {
            int closest = 0;
            for (int l = 1; l < levels.Count; l++) if (Distance(levels[l], c) < Distance(levels[closest], c)) closest = l;
            Mark(x, y, closest);
        }
        // With the colours known, small remains between letters count too: a stroke is never three pixels of exactly that colour.
        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++)
                for (int l = 0; l < levels.Count && ground[y * w + x] < 0; l++)
                {
                    bool same = true;
                    for (int dy = -1; dy <= 1 && same; dy++)
                        for (int dx = -1; dx <= 1 && same; dx++) same = Distance(At(x + dx, y + dy), levels[l]) < 12;
                    if (same) Mark(x, y, l);
                }
        while (open.TryDequeue(out var p)) { Mark(p.X - 1, p.Y, p.L); Mark(p.X + 1, p.Y, p.L); Mark(p.X, p.Y - 1, p.L); Mark(p.X, p.Y + 1, p.L); }
        return (levels, ground);
    }

    /// A line crossing the whole rectangle, such as a table border.
    public bool HasRule(SKRect rect, bool vertical) => HasRule(rect, vertical, 1);
    public bool HasRule(SKRect rect, bool vertical, float share)
    {
        var r = ToPixels(rect);
        var (bg, _) = Background(r);
        bool Ink(int x, int y) => Distance(Pixel(x, y), bg) > 24;
        return vertical
            ? Enumerable.Range(r.Left, r.Width).Any(x => Enumerable.Range(r.Top, r.Height).Count(y => Ink(x, y)) >= share * r.Height)
            : Enumerable.Range(r.Top, r.Height).Any(y => Enumerable.Range(r.Left, r.Width).Count(x => Ink(x, y)) >= share * r.Width);
    }

    /// A thin vertical line with the same colour on both sides. The edge of a coloured area is none.
    public bool HasBorder(SKRect rect)
    {
        var r = ToPixels(rect);
        var (bg, share) = Background(r);
        bool Plain(int x) => Enumerable.Range(r.Top, r.Height).Count(y => Distance(Pixel(x, y), bg) <= 24) > 0.8f * r.Height;
        return share > 0.3f && r.Width >= 3 && Plain(r.Left) && Plain(r.Right - 1) && HasRule(rect, true);
    }

    /// The vertical position of everything that has the size of a letter, and the pixel rows that cut through letters or pictures.
    public (List<int> Middles, bool[] Blocked) Letters()
    {
        int w = bitmap.Width, h = bitmap.Height;
        var (bg, _) = Background(new(0, 0, w, h));
        var seen = new bool[w * h];
        var blocked = new bool[h];
        var middles = new List<int>();
        var stack = new Stack<int>();
        for (int i = 0; i < seen.Length; i++)
        {
            if (seen[i] || Distance(_pixels[i], bg) <= 60) continue;
            int left = w, right = 0, top = h, bottom = 0, count = 0;
            seen[i] = true; stack.Push(i);
            while (stack.TryPop(out int p))
            {
                int px = p % w, py = p / w;
                count++;
                left = Math.Min(left, px); right = Math.Max(right, px); top = Math.Min(top, py); bottom = Math.Max(bottom, py);
                for (int y = Math.Max(0, py - 1); y <= Math.Min(h - 1, py + 1); y++)
                    for (int x = Math.Max(0, px - 1); x <= Math.Min(w - 1, px + 1); x++)
                        if (!seen[y * w + x] && Distance(_pixels[y * w + x], bg) > 60) { seen[y * w + x] = true; stack.Push(y * w + x); }
            }
            int bw = right - left + 1, bh = bottom - top + 1;
            if (count < 5) continue;
            bool letter = bh is >= 5 and <= 45 && bw <= 160 && bw >= 2;
            if (letter) middles.Add((top + bottom) / 2);
            // Lines and the grid of a table are thin: a cut may cross them.
            if (letter || Math.Min(bw, bh) > 6 && count > 0.12f * bw * bh)
                for (int y = top; y <= bottom; y++) blocked[y] = true;
        }
        return (middles, blocked);
    }

    readonly Dictionary<SKRectI, (SKColor Background, float Share, int[] InRow, int[] InColumn)> _boxes = [];

    /// Widens a box while the next strip of pixels is plain background and no other text is hit.
    public SKRect Grow(SKRect box, float left, float up, float right, float down, IReadOnlyList<SKRect> obstacles)
    {
        var r = ToPixels(box);
        // The same box is asked about more than once, with other obstacles: its pixels are counted once.
        if (!_boxes.TryGetValue(r, out var counted))
        {
            var (colour, part) = Background(r);
            int[] perRow = new int[r.Height], perColumn = new int[r.Width];
            if (part >= 0.6f)
                for (int y = r.Top; y < r.Bottom; y++)
                    for (int x = r.Left; x < r.Right; x++)
                        if (Distance(Pixel(x, y), colour) > 24) { perRow[y - r.Top]++; perColumn[x - r.Left]++; }
            _boxes[r] = counted = (colour, part, perRow, perColumn);
        }
        var (bg, share, inRow, inColumn) = counted;
        if (share < 0.6f) return box;
        var walls = obstacles.Select(ToPixels).ToList();
        const int step = 2;

        // A table rule that already touches the box runs on beside it: it does not block the way along itself.
        var inside = r; // r grows below
        bool Row(int y) => y >= inside.Top && y < inside.Bottom && inRow[y - inside.Top] > 0.9f * inside.Width;
        bool Column(int x) => x >= inside.Left && x < inside.Right && inColumn[x - inside.Left] > 0.9f * inside.Height;

        bool Free(SKRectI s, int trim = 0)
        {
            bool sideways = s.Width == step;
            if (s.Left < 0 || s.Top < 0 || s.Right > bitmap.Width || s.Bottom > bitmap.Height) return false;
            var cut = new SKRectI(s.Left, s.Top + trim, s.Right, s.Bottom - trim);
            foreach (var w in walls) if (w.IntersectsWith(cut)) return false;
            for (int y = s.Top; y < s.Bottom; y++)
                for (int x = s.Left; x < s.Right; x++)
                    if (Distance(Pixel(x, y), bg) > 24 && !(sideways ? Row(y) : Column(x))) return false;
            return true;
        }
        int pad = (int)(Math.Max(1.5f, 0.1f * Math.Min(box.Height, 40)) * scale); // large type needs more air before a border
        int inset = (int)(0.12f * Math.Min(box.Height, 20) * scale); // lines set tightly overlap by a hair: that does not block the way sideways
        int Extend(float limit, Func<int, SKRectI> strip, int trim = 0)
        {
            int n = 0;
            while (n < limit * scale && Free(strip(n), trim)) n += step;
            return n >= limit * scale ? n : Math.Max(0, n - pad);
        }
        r.Right += Extend(right, n => new(r.Right + n, r.Top, r.Right + n + step, r.Bottom), inset);
        r.Left -= Extend(left, n => new(r.Left - n - step, r.Top, r.Left - n, r.Bottom), inset);
        r.Bottom += Extend(down, n => new(r.Left, r.Bottom + n, r.Right, r.Bottom + n + step));
        r.Top -= Extend(up, n => new(r.Left, r.Top - n - step, r.Right, r.Top - n));
        return SKRect.Union(box, new(r.Left / scale, r.Top / scale, r.Right / scale, r.Bottom / scale));
    }

    /// Something is drawn in this rectangle, such as a check box in front of a label.
    public bool HasInk(SKRect rect, SKRect around)
    {
        if (rect.Width * scale < 2) return false;
        var r = ToPixels(rect);
        var (bg, _) = Background(ToPixels(around));
        int n = 0;
        for (int y = r.Top; y < r.Bottom; y++)
            for (int x = r.Left; x < r.Right; x++)
                if (Distance(Pixel(x, y), bg) > 60 && ++n >= 6) return true;
        return false;
    }

    /// A check box at the start of a text box (points). Returns its right edge, so the text can start behind it.
    public float? CheckBox(SKRect box, float lineHeight)
    {
        float h = lineHeight * scale;
        var r = Clip(new((int)(box.Left * scale - 1.4f * h), (int)(box.Top * scale - 0.4f * h), (int)(box.Left * scale + 1.8f * h), (int)(Math.Min(box.Bottom, box.Top + 2.2f * lineHeight) * scale + 0.3f * h)));
        var (bg, share) = Background(r);
        if (share < 0.5f) return null;
        int w = r.Width, n = r.Height;
        var seen = new bool[w * n];
        bool Ink(int x, int y) => Distance(Pixel(r.Left + x, r.Top + y), bg) > 60;
        var stack = new Stack<(int X, int Y)>();
        for (int i = 0; i < seen.Length; i++)
        {
            if (seen[i] || !Ink(i % w, i / w)) continue;
            int left = w, right = 0, top = n, bottom = 0, count = 0;
            seen[i] = true; stack.Push((i % w, i / w));
            var rows = new Dictionary<int, int>(); var columns = new Dictionary<int, int>();
            while (stack.TryPop(out var p))
            {
                count++;
                rows[p.Y] = rows.GetValueOrDefault(p.Y) + 1; columns[p.X] = columns.GetValueOrDefault(p.X) + 1;
                left = Math.Min(left, p.X); right = Math.Max(right, p.X); top = Math.Min(top, p.Y); bottom = Math.Max(bottom, p.Y);
                for (int y = Math.Max(0, p.Y - 1); y <= Math.Min(n - 1, p.Y + 1); y++)
                    for (int x = Math.Max(0, p.X - 1); x <= Math.Min(w - 1, p.X + 1); x++)
                        if (!seen[y * w + x] && Ink(x, y)) { seen[y * w + x] = true; stack.Push((x, y)); }
            }
            int bw = right - left + 1, bh = bottom - top + 1;
            bool size = bw > 0.4f * h && bw < 1.5f * h && bh > 0.4f * h && bh < 1.5f * h && bw < 2 * bh && bh < 2 * bw;
            // Four full sides and an empty middle.
            bool Side(Dictionary<int, int> d, int at, int length) => Enumerable.Range(at - 1, 3).Any(k => d.GetValueOrDefault(k) > 0.85f * length);
            bool frame = size && left > 0 && top > 0 && right < w - 1 && bottom < n - 1 && count < 0.6f * bw * bh
                && Side(rows, top, bw) && Side(rows, bottom, bw) && Side(columns, left, bh) && Side(columns, right, bh);
            float edge = (r.Left + right + 1) / scale;
            if (frame && edge > box.Left) return edge;
        }
        return null;
    }

    public sealed record Underline(SKRect Rect, float Thickness, SKColor Color, SKColor Background);

    /// Underlines are separate drawings in a PDF. Finds one under a line of text; a rule that runs on past the text is a border.
    public Underline? FindUnderline(SKRect line, float baseline)
    {
        var r = ToPixels(new(line.Left, baseline + 0.3f, line.Right, line.Bottom + line.Height * 0.1f));
        var (bg, _) = Background(ToPixels(line));
        int margin = (int)(line.Height * 0.4f * scale), top = -1, bottom = -1;
        var color = bg;
        for (int y = r.Top; y < r.Bottom; y++)
        {
            int n = 0;
            for (int x = r.Left; x < r.Right; x++) if (Distance(Pixel(x, y), bg) > 60) n++;
            bool Outside(int x) => x >= 0 && x < bitmap.Width && Distance(Pixel(x, y), bg) > 60;
            if (n < 0.95 * r.Width || Outside(r.Left - margin) || Outside(r.Right + margin)) { if (top >= 0) break; continue; }
            if (top < 0) top = y;
            bottom = y + 1;
            color = Pixel((r.Left + r.Right) / 2, (top + bottom) / 2);
        }
        if (top < 0 || (bottom - top) / scale > line.Height * 0.15f) return null;
        return new(new((r.Left - margin * 0.5f) / scale, (top - 1.5f) / scale, (r.Right + margin * 0.5f) / scale, (bottom + 1.5f) / scale), (bottom - top) / scale, color, bg);
    }

    /// All underlined stretches of a line. The same rule as above decides what is a border.
    public List<SKRect> Underlines(SKRect line, float baseline)
    {
        var found = new List<SKRect>();
        var r = ToPixels(new(line.Left - line.Height * 0.3f, baseline + 0.3f, line.Right + line.Height * 0.3f, line.Bottom + line.Height * 0.1f));
        var (bg, _) = Background(ToPixels(line));
        bool Ink(int x, int y) => Distance(Pixel(x, y), bg) > 60;
        for (int y = r.Top; y < r.Bottom; y++)
            for (int x = r.Left; x < r.Right; x++)
            {
                if (!Ink(x, y)) continue;
                int from = x;
                while (x < r.Right && Ink(x, y)) x++;
                float left = from / scale, right = x / scale;
                if (from == r.Left || x == r.Right || right - left < 0.08f * line.Height) continue;
                int i = found.FindIndex(u => Math.Abs(u.Left - left) < 1 && Math.Abs(u.Right - right) < 1);
                if (i >= 0) found[i] = SKRect.Union(found[i], new(left, y / scale, right, (y + 1) / scale));
                else found.Add(new(left, y / scale, right, (y + 1) / scale));
            }
        // The edge of a picture or a coloured area has more of it above or below.
        bool Alone(SKRect u)
        {
            int left = (int)(u.Left * scale), right = Math.Min(bitmap.Width, (int)(u.Right * scale)), above = (int)(u.Top * scale) - 3, below = (int)MathF.Ceiling(u.Bottom * scale) + 2;
            return above >= 0 && below < bitmap.Height && new[] { above, below }.All(y => Enumerable.Range(left, right - left).Count(x => Ink(x, y)) < 0.1f * (right - left));
        }
        // Browsers leave the line out under letters like g and p.
        var joined = new List<SKRect>();
        foreach (var u in found.Where(u => u.Height < line.Height * 0.12f && Alone(u)).OrderBy(u => u.Left))
            if (joined.FindIndex(o => Math.Abs(o.Top - u.Top) < 0.5f && Math.Abs(o.Bottom - u.Bottom) < 0.5f && u.Left - o.Right < 0.8f * line.Height) is var i and >= 0) joined[i] = SKRect.Union(joined[i], u);
            else joined.Add(u);
        return joined.Where(u => u.Width > 0.35f * line.Height).ToList();
    }

    /// The colour behind something small, if it is plain there.
    public SKColor? Plain(SKRect rect)
    {
        var (color, share) = Background(ToPixels(rect));
        return share > 0.5f ? color : null;
    }

    /// The colour text really has on the page: transparency, patterns and spot colours make it differ from the one in the file.
    public SKColor? TextColor(Raster original, SKRect line)
    {
        var r = ToPixels(line);
        var changed = new List<(int Change, SKColor Color)>();
        for (int y = r.Top; y < r.Bottom; y++)
            for (int x = r.Left; x < r.Right; x++)
                if (Distance(Pixel(x, y), original.Pixel(x, y)) is var d and > 40) changed.Add((d, original.Pixel(x, y)));
        if (changed.Count < 40) return null;
        var full = changed.OrderByDescending(c => c.Change).Take(Math.Max(12, changed.Count / 12)).Select(c => c.Color).ToList();
        var color = Average(full);
        return full.Count(c => Distance(c, color) < 20) > 0.8f * full.Count ? color : null; // several colours: leave them as they are
    }

    public sealed record Erased(SKRect Ink, SKColor Color, SKBitmap Patch, SKRect PatchRect, bool Plain);
}
