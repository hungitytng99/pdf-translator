using SkiaSharp;

namespace PdfTranslator;

/// <summary>Pixel work on a rendered page: measuring free space, and lifting text off images.</summary>
sealed class Raster(SKBitmap bitmap, float scale)
{
    public SKBitmap Bitmap => bitmap;
    public float Scale => scale; // pixels per point

    readonly SKColor[] _pixels = bitmap.Pixels; // much faster than asking the bitmap each time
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
        var counts = new Dictionary<int, (int N, SKColor C)>();
        int total = 0;
        for (int y = r.Top; y < r.Bottom; y++)
            for (int x = r.Left; x < r.Right; x++)
            {
                var c = Pixel(x, y);
                int k = (c.Red >> 3) << 10 | (c.Green >> 3) << 5 | c.Blue >> 3;
                counts[k] = counts.TryGetValue(k, out var v) ? (v.N + 1, v.C) : (1, c);
                total++;
            }
        var mode = counts.Values.MaxBy(v => v.N).C;
        return (mode, counts.Values.Where(v => Distance(v.C, mode) < 24).Sum(v => v.N) / (float)total);
    }

    static SKColor Average(IEnumerable<SKColor> colors)
    {
        var list = colors.ToList();
        return new((byte)list.Average(c => c.Red), (byte)list.Average(c => c.Green), (byte)list.Average(c => c.Blue));
    }

    /// Areas of one colour wider than the stroke of a letter, and for each pixel the area colour it belongs to, or -1.
    (List<SKColor> Levels, int[] Ground) FlatAreas(SKRectI r, int radius)
    {
        int w = r.Width, h = r.Height;
        SKColor At(int x, int y) => Pixel(r.Left + x, r.Top + y);
        // Uniform windows: the range of each channel within the radius, first along rows, then along columns.
        var uniform = new bool[w * h];
        Array.Fill(uniform, true);
        foreach (int shift in new[] { 16, 8, 0 })
        {
            byte[] low = new byte[w * h], high = new byte[w * h];
            for (int y = 0; y < h; y++)
                for (int x = radius; x < w - radius; x++)
                {
                    byte min = 255, max = 0;
                    for (int k = -radius; k <= radius; k++) { byte v = (byte)((uint)At(x + k, y) >> shift); min = Math.Min(min, v); max = Math.Max(max, v); }
                    (low[y * w + x], high[y * w + x]) = (min, max);
                }
            for (int y = radius; y < h - radius; y++)
                for (int x = radius; x < w - radius; x++)
                {
                    if (!uniform[y * w + x]) continue;
                    byte min = 255, max = 0;
                    for (int k = -radius; k <= radius; k++) { min = Math.Min(min, low[(y + k) * w + x]); max = Math.Max(max, high[(y + k) * w + x]); }
                    uniform[y * w + x] = max - min < 14;
                }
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
        foreach (var (x, y, c) in flat) Mark(x, y, Enumerable.Range(0, levels.Count).MinBy(l => Distance(levels[l], c)));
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

    /// Widens a box while the next strip of pixels is plain background and no other text is hit.
    public SKRect Grow(SKRect box, float left, float up, float right, float down, IReadOnlyList<SKRect> obstacles)
    {
        var r = ToPixels(box);
        var (bg, share) = Background(r);
        if (share < 0.6f) return box;
        var walls = obstacles.Select(ToPixels).ToList();
        const int step = 2;

        // A table rule that already touches the box runs on beside it: it does not block the way along itself.
        var rows = Enumerable.Range(r.Top, r.Height).Where(y => Enumerable.Range(r.Left, r.Width).Count(x => Distance(Pixel(x, y), bg) > 24) > 0.9f * r.Width).ToHashSet();
        var columns = Enumerable.Range(r.Left, r.Width).Where(x => Enumerable.Range(r.Top, r.Height).Count(y => Distance(Pixel(x, y), bg) > 24) > 0.9f * r.Height).ToHashSet();

        bool Free(SKRectI s, int trim = 0)
        {
            bool sideways = s.Width == step;
            if (s.Left < 0 || s.Top < 0 || s.Right > bitmap.Width || s.Bottom > bitmap.Height) return false;
            if (walls.Any(w => w.IntersectsWith(new(s.Left, s.Top + trim, s.Right, s.Bottom - trim)))) return false;
            for (int y = s.Top; y < s.Bottom; y++)
                for (int x = s.Left; x < s.Right; x++)
                    if (Distance(Pixel(x, y), bg) > 24 && !(sideways ? rows.Contains(y) : columns.Contains(x))) return false;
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

    /// <summary>
    /// Erases one line of text found by the model. The model's box is only approximately tight, so the exact extent comes
    /// from the pixels: connected shapes inside the box are letters, shapes that continue outside it are drawing lines and stay.
    /// </summary>
    /// <param name="block">all lines of the same text: letters of tight lines can touch each other</param>
    public Erased? EraseLine(PixelBox box, IReadOnlyList<PixelBox> block)
    {
        int h = (int)(box.Y2 - box.Y1), w = (int)(box.X2 - box.X1);
        if (h < 3 || w < 3) return null;
        SKRectI Around(PixelBox b, int margin) => new((int)b.X1 - margin, (int)b.Y1 - margin, (int)b.X2 + margin, (int)b.Y2 + margin);
        var core = Around(box, h / 6);
        var close = block.Where(b => Math.Min(b.Y2 - box.Y1, box.Y2 - b.Y1) > -h * 0.6f && Math.Min(b.X2 - box.X1, box.X2 - b.X1) > 0).ToList();
        var cores = close.Select(b => Around(b, h / 6)).Append(core).ToList();
        var area = Clip(close.Select(b => Around(b, h / 2)).Append(Around(box, h / 2)).Aggregate(SKRectI.Union));
        int aw = area.Width, ah = area.Height;
        var (bg, share) = Background(Clip(core));
        bool plain = share > 0.45f;

        var ink = new bool[aw * ah];
        for (int y = 0; y < ah; y++)
            for (int x = 0; x < aw; x++)
                ink[y * aw + x] = Distance(Pixel(area.Left + x, area.Top + y), bg) > 40;

        // Text over a watermark or across two fills: the page behind it is every flat area, whatever its colour.
        // What is neither flat nor the soft edge between two flat areas is ink.
        var (levels, ground) = FlatAreas(area, Math.Max(2, h / 7));
        SKColor At(int i) => Pixel(area.Left + i % aw, area.Top + i / aw);
        var inCore = Enumerable.Range(0, aw * ah).Where(i => core.Contains(area.Left + i % aw, area.Top + i / aw)).ToList();
        // A label on a photo: only the colours behind the text itself count, not those of the photo around it.
        var behind = levels.Select((_, l) => inCore.Count(i => ground[i] == l)).ToList();
        if (levels.Count > 1 && behind.Max() > 0.4f * inCore.Count && behind.Count(n => n > 0.04f * inCore.Count) == 1)
        {
            int only = behind.IndexOf(behind.Max());
            (levels, bg) = ([levels[only]], levels[only]);
            for (int i = 0; i < ground.Length; i++) ground[i] = ground[i] == only ? 0 : -1;
            for (int i = 0; i < ink.Length; i++) ink[i] = Distance(At(i), bg) > 40;
            plain = true;
        }
        bool flat = levels.Count > 0 && inCore.Count(i => ground[i] >= 0) > 0.4f * inCore.Count;
        SKColor? letterColor = null;
        if (flat && levels.Count > 1)
        {
            plain = true;
            int soft = Math.Clamp(h / 3, 3, 6); // enlarged pictures have wide soft edges
            for (int i = 0; i < ink.Length; i++)
            {
                ink[i] = false;
                if (ground[i] >= 0) continue;
                var c = At(i);
                var near = new HashSet<int>();
                for (int y = Math.Max(0, i / aw - soft); y <= Math.Min(ah - 1, i / aw + soft); y++)
                    for (int x = Math.Max(0, i % aw - soft); x <= Math.Min(aw - 1, i % aw + soft); x++)
                        if (ground[y * aw + x] >= 0) near.Add(ground[y * aw + x]);
                bool Between(Func<SKColor, byte> channel) => channel(c) >= near.Min(n => channel(levels[n])) - 20 && channel(c) <= near.Max(n => channel(levels[n])) + 20;
                ink[i] = near.Count < 2 || !(Between(v => v.Red) && Between(v => v.Green) && Between(v => v.Blue));
            }
            int Contrast(SKColor c) => levels.Min(l => Distance(c, l));
            var far = inCore.Where(i => ink[i]).Select(At).OrderByDescending(Contrast).ToList();
            if (far.Count > 0)
            {
                letterColor = Average(far.Take(Math.Max(1, far.Count / 5)));
                // Pale fringes can join a letter to the check box or line beside it: only the strokes themselves decide what belongs together.
                int faint = Contrast(letterColor.Value) * 35 / 100;
                for (int i = 0; i < ink.Length; i++) ink[i] = ink[i] && Contrast(At(i)) > faint;
            }
        }

        // Letters in a narrow table cell touch its borders. A border runs on past the text, so it is taken out before the letters are collected.
        var rule = new bool[aw * ah];
        void FindRules(int length, int lanes, Func<int, int, int> at, int shortest)
        {
            for (int lane = 0; lane < lanes; lane++)
                for (int k = 0; k < length; k++)
                {
                    if (!ink[at(lane, k)]) continue;
                    int from = k;
                    while (k < length && ink[at(lane, k)]) k++;
                    if (k - from >= shortest && (from == 0 || k == length)) for (int i = from; i < k; i++) rule[at(lane, i)] = true;
                }
        }
        FindRules(aw, ah, (y, x) => y * aw + x, 3 * h);
        FindRules(ah, aw, (x, y) => y * aw + x, Math.Max(3 * h / 2, ah * 2 / 3));
        // A filled area is no border: there the squares around its pixels are full. Where two borders cross, their corners are empty.
        int q = Math.Max(2, h / 6);
        bool Rule(int x, int y) => x < 0 || y < 0 || x >= aw || y >= ah || rule[y * aw + x];
        for (int i = 0; i < rule.Length; i++)
            if (rule[i] && Rule(i % aw - q, i / aw - q) && Rule(i % aw + q, i / aw - q) && Rule(i % aw - q, i / aw + q) && Rule(i % aw + q, i / aw + q)
                && Rule(i % aw - q, i / aw) && Rule(i % aw + q, i / aw) && Rule(i % aw, i / aw - q) && Rule(i % aw, i / aw + q)) { Array.Clear(rule); break; }

        int edge = Math.Max(2, h / 40);
        var text = new bool[aw * ah];
        var seen = new bool[aw * ah];
        var bounds = SKRectI.Empty;
        var colors = new List<SKColor>();
        var stack = new Stack<int>();
        var shape = new List<int>();
        bool InBox(int p) => area.Left + p % aw >= box.X1 && area.Left + p % aw < box.X2 && area.Top + p / aw >= box.Y1 && area.Top + p / aw < box.Y2;
        SKColor Strongest() => Average(colors.OrderByDescending(c => Distance(c, bg)).Take(Math.Max(1, colors.Count / (h < 30 ? 25 : 5))));
        // The colour of the letters, or a mix of it with the background.
        bool Blend(List<int> shape, SKColor letter)
        {
            float dr = letter.Red - bg.Red, dg = letter.Green - bg.Green, db = letter.Blue - bg.Blue, all = dr * dr + dg * dg + db * db;
            return all > 0 && shape.Count(i =>
            {
                var c = At(i);
                float f = Math.Clamp(((c.Red - bg.Red) * dr + (c.Green - bg.Green) * dg + (c.Blue - bg.Blue) * db) / all, 0, 1);
                return f > 0.15f && Distance(c, new((byte)(bg.Red + f * dr), (byte)(bg.Green + f * dg), (byte)(bg.Blue + f * db))) < 40;
            }) > 0.6f * shape.Count;
        }
        void Take(List<int> shape)
        {
            int l = shape.Min(p => p % aw), r = shape.Max(p => p % aw), t = shape.Min(p => p / aw), b = shape.Max(p => p / aw);
            foreach (int p in shape) { text[p] = true; if (InBox(p)) colors.Add(At(p)); }
            var s = new SKRectI(area.Left + l, area.Top + t, area.Left + r + 1, area.Top + b + 1);
            bounds = bounds.IsEmpty ? s : SKRectI.Union(bounds, s);
        }
        for (int i = 0; i < ink.Length; i++)
        {
            if (!ink[i] || seen[i] || rule[i]) continue;
            shape.Clear(); stack.Push(i); seen[i] = true;
            int l = aw, t = ah, r = 0, b = 0;
            while (stack.TryPop(out int p))
            {
                shape.Add(p);
                int px = p % aw, py = p / aw;
                l = Math.Min(l, px); r = Math.Max(r, px); t = Math.Min(t, py); b = Math.Max(b, py);
                for (int ny = Math.Max(0, py - 1); ny <= Math.Min(ah - 1, py + 1); ny++)
                    for (int nx = Math.Max(0, px - 1); nx <= Math.Min(aw - 1, px + 1); nx++)
                        if (ink[ny * aw + nx] && !rule[ny * aw + nx] && !seen[ny * aw + nx]) { seen[ny * aw + nx] = true; stack.Push(ny * aw + nx); }
            }
            bool leaves = l == 0 || t == 0 || r == aw - 1 || b == ah - 1;
            int inside = shape.Count(p => cores.Any(c => c.Contains(area.Left + p % aw, area.Top + p / aw)));
            int own = shape.Count(p => core.Contains(area.Left + p % aw, area.Top + p / aw));
            // A letter that touches the check box or mark beside it: the shape stays within the height of the line,
            // so cut it at the side of the text box. (Table lines and drawings go on above or below.)
            if (plain && own > 0.6f * shape.Count && (l + area.Left < core.Left || r + area.Left >= core.Right)
                && t + area.Top >= core.Top - 1 && b + area.Top <= core.Bottom && b - t > 0.4f * h)
            {
                shape.RemoveAll(p => area.Left + p % aw < box.X1 - 1 || area.Left + p % aw > box.X2 + 1);
                if (shape.Count == 0) continue;
                (l, r) = (shape.Min(p => p % aw), shape.Max(p => p % aw));
                (t, b) = (shape.Min(p => p / aw), shape.Max(p => p / aw));
                leaves = false; inside = own = shape.Count;
            }
            if (own == 0 || plain && (leaves || inside < shape.Count * 0.6 || own < shape.Count * 0.3)) continue;
            // A border is rarely straight to the pixel: what clings to it over its whole length is the rest of its width, not a letter.
            if (shape.All(p => Enumerable.Range(-edge, 2 * edge + 1).Any(d => p % aw + d >= 0 && p % aw + d < aw && rule[p + d] || p / aw + d >= 0 && p / aw + d < ah && rule[p + d * aw]))) continue;
            // Beside a small label lies the photo it is set on.
            if (plain && shape.Count(InBox) < 0.2f * shape.Count && colors.Count > 20 && !Blend(shape, Strongest())) continue;
            Take(shape);
        }

        // Letters that touch a picture or a drawing: what has their colour inside the line is a letter, unless it runs through.
        if (plain && colors.Count > 20)
        {
            var strong = Strongest();
            var left = new HashSet<int>(Enumerable.Range(0, ink.Length).Where(i => ink[i] && !text[i] && !rule[i] && core.Contains(area.Left + i % aw, area.Top + i / aw) && Blend([i], strong)));
            while (left.Count > 0)
            {
                shape.Clear(); int start = left.First(); left.Remove(start); stack.Push(start);
                while (stack.TryPop(out int p))
                {
                    shape.Add(p);
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                            if (p % aw + dx >= 0 && p % aw + dx < aw && left.Remove(p + dy * aw + dx)) stack.Push(p + dy * aw + dx);
                }
                int l = shape.Min(p => p % aw) + area.Left, r = shape.Max(p => p % aw) + area.Left, t = shape.Min(p => p / aw) + area.Top, b = shape.Max(p => p / aw) + area.Top;
                bool through = t <= core.Top && b >= core.Bottom - 1 || l <= core.Left && r >= core.Right - 1;
                if (!through && r - l < 2.5f * h && shape.Count(InBox) > 0.5f * shape.Count && shape.Count > 0.01f * h * h) Take(shape);
            }
        }
        if (bounds.IsEmpty) return null;
        if (!plain) bounds = Clip(core);

        // Grow the mask over the antialiased fringe, then fill it from the nearest clean pixels on the same row.
        int fringe = Math.Max(2, h / 14);
        var mask = new bool[aw * ah];
        for (int y = 0; y < ah; y++)
            for (int x = 0; x < aw; x++)
                if (text[y * aw + x])
                    for (int ny = Math.Max(0, y - fringe); ny <= Math.Min(ah - 1, y + fringe); ny++)
                        for (int nx = Math.Max(0, x - fringe); nx <= Math.Min(aw - 1, x + fringe); nx++)
                            if (!ink[ny * aw + nx] || text[ny * aw + nx]) mask[ny * aw + nx] = true;

        // Soft remains of the letters that are neither ink nor clean page, a little farther out.
        int halo = flat ? levels.Count > 1 ? Math.Clamp(h / 3, 3, 6) : fringe + 1 : 0;
        for (int i = 0; i < text.Length; i++)
            if (text[i])
                for (int ny = Math.Max(0, i / aw - halo); ny <= Math.Min(ah - 1, i / aw + halo); ny++)
                    for (int nx = Math.Max(0, i % aw - halo); nx <= Math.Min(aw - 1, i % aw + halo); nx++)
                        if (ground[ny * aw + nx] < 0 && !ink[ny * aw + nx] && cores.Any(c => c.Contains(area.Left + nx, area.Top + ny))) mask[ny * aw + nx] = true;

        var patch = new SKBitmap(aw, ah, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        patch.Erase(SKColors.Transparent);
        for (int y = 0; y < ah; y++)
            for (int x = 0; x < aw; x++)
            {
                if (!mask[y * aw + x]) continue;
                int l = x, r = x;
                bool Usable(int c) => !mask[y * aw + c] && !ink[y * aw + c];
                while (l >= 0 && !Usable(l)) l--;
                while (r < aw && !Usable(r)) r++;
                if (flat)
                {
                    // Flat colours: take the nearest clean pixel in any direction. Blending would smear the soft edges of nearby letters.
                    bool Clean(int cx, int cy) => cx >= 0 && cy >= 0 && cx < aw && cy < ah && !mask[cy * aw + cx] && ground[cy * aw + cx] >= 0;
                    SKColor? found = null;
                    if (levels.Count > 1)
                    {
                        // Near the edge of a watermark one pixel says little: all clean pixels around vote, the closest count most.
                        int reach = Math.Clamp(h, 6, 14);
                        var votes = new float[levels.Count];
                        for (int cy = y - reach; cy <= y + reach; cy++)
                            for (int cx = x - reach; cx <= x + reach; cx++)
                                if (Clean(cx, cy)) votes[ground[cy * aw + cx]] += 1f / MathF.Pow((cx - x) * (cx - x) + (cy - y) * (cy - y), 1.5f);
                        int best = Array.IndexOf(votes, votes.Max());
                        if (votes[best] > 0) found = levels[best];
                    }
                    for (int d = 1; d < aw + ah && found == null; d++)
                        foreach (var (cx, cy) in new[] { (x - d, y), (x + d, y), (x, y - d), (x, y + d) })
                            if (Clean(cx, cy)) { found = Pixel(area.Left + cx, area.Top + cy); break; }
                    patch.SetPixel(x, y, found ?? bg);
                    continue;
                }
                var a = l >= 0 ? Pixel(area.Left + l, area.Top + y) : bg;
                var b = r < aw ? Pixel(area.Left + r, area.Top + y) : bg;
                float f = r == l ? 0 : (x - l) / (float)(r - l);
                patch.SetPixel(x, y, new SKColor((byte)(a.Red + (b.Red - a.Red) * f), (byte)(a.Green + (b.Green - a.Green) * f), (byte)(a.Blue + (b.Blue - a.Blue) * f)));
            }
        for (int y = 0; y < ah; y++)
            for (int x = 0; x < aw; x++)
                if (patch.GetPixel(x, y) is { Alpha: > 0 } c) { bitmap.SetPixel(area.Left + x, area.Top + y, c); _pixels[(area.Top + y) * bitmap.Width + area.Left + x] = c; }

        // Cover the whole line, not only the letters: with holes or soft edges in the patch the old letters shine through
        // when a viewer zooms out. Only a drawing line that crosses the text needs a transparent patch around it.
        var cover = Clip(new(Math.Max(area.Left, bounds.Left - fringe), Math.Max(area.Top, bounds.Top - fringe), Math.Min(area.Right, bounds.Right + fringe), Math.Min(area.Bottom, bounds.Bottom + fringe)));
        // Keep a pixel away from table lines next to the text: viewers round the edge of a picture outwards and would hide them.
        bool Line(int x0, int x1, int y0, int y1)
        {
            for (int y = Math.Max(0, y0 - area.Top); y < Math.Min(ah, y1 - area.Top); y++)
                for (int x = Math.Max(0, x0 - area.Left); x < Math.Min(aw, x1 - area.Left); x++)
                    if (ink[y * aw + x] && !text[y * aw + x]) return true;
            return false;
        }
        while (cover.Top < bounds.Top - 1 && Line(cover.Left, cover.Right, cover.Top - 1, cover.Top + 1)) cover.Top++;
        while (cover.Bottom > bounds.Bottom + 1 && Line(cover.Left, cover.Right, cover.Bottom - 1, cover.Bottom + 1)) cover.Bottom--;
        while (cover.Left < bounds.Left - 1 && Line(cover.Left - 1, cover.Left + 1, cover.Top, cover.Bottom)) cover.Left++;
        while (cover.Right > bounds.Right + 1 && Line(cover.Right - 1, cover.Right + 1, cover.Top, cover.Bottom)) cover.Right--;
        // Still right beside a line: leave the patch transparent there instead.
        bool crossed = Line(cover.Left, cover.Right, cover.Top - 1, cover.Top + 1) || Line(cover.Left, cover.Right, cover.Bottom - 1, cover.Bottom + 1)
            || Line(cover.Left - 1, cover.Left + 1, cover.Top, cover.Bottom) || Line(cover.Right - 1, cover.Right + 1, cover.Top, cover.Bottom);
        for (int y = cover.Top - area.Top; y < cover.Bottom - area.Top; y++)
            for (int x = cover.Left - area.Left; x < cover.Right - area.Left; x++)
                if (ink[y * aw + x] && !text[y * aw + x]) crossed = true;
                else if (!mask[y * aw + x]) patch.SetPixel(x, y, Pixel(area.Left + x, area.Top + y).WithAlpha(255));
        if (!crossed)
        {
            var solidPatch = new SKBitmap(cover.Width, cover.Height, SKColorType.Rgb888x, SKAlphaType.Opaque);
            for (int y = 0; y < cover.Height; y++)
                for (int x = 0; x < cover.Width; x++) solidPatch.SetPixel(x, y, Pixel(cover.Left + x, cover.Top + y));
            patch.Dispose();
            (patch, area) = (solidPatch, cover);
        }

        SKRect Points(SKRectI r) => new(r.Left / scale, r.Top / scale, r.Right / scale, r.Bottom / scale);
        // Edges of letters are blended with the background; the most contrasting pixels show the real colour.
        // The thin strokes of small letters reach it in few places only.
        var color = letterColor ?? (colors.Count > 0 ? Strongest() : SKColors.Black);
        return new Erased(Points(bounds), color, patch, Points(area), plain);
    }
}
