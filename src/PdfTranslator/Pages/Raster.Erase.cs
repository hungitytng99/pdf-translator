using SkiaSharp;

namespace PdfTranslator;

// Erasing text that is part of a picture.
sealed partial class Raster
{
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
        // For every pixel of the area: inside this line, inside any line of the block.
        bool[] own1 = new bool[aw * ah], any1 = new bool[aw * ah];
        void Fill(bool[] mask, SKRectI c)
        {
            for (int y = Math.Max(c.Top, area.Top); y < Math.Min(c.Bottom, area.Bottom); y++)
                Array.Fill(mask, true, (y - area.Top) * aw + Math.Max(c.Left, area.Left) - area.Left, Math.Max(0, Math.Min(c.Right, area.Right) - Math.Max(c.Left, area.Left)));
        }
        Fill(own1, core);
        foreach (var c in cores) Fill(any1, c);
        bool plain = share > 0.45f;

        // No colour prevails: on a gradient or a photo the most common one can be that of the letters. What lies around the text tells.
        Func<int, SKColor> behindAt = _ => bg;
        bool gradient = false, letters = false;
        var strokes = bg;
        if (!plain)
        {
            var around = new List<int>();
            for (int i = 0; i < any1.Length; i++) if (!any1[i]) around.Add(i);
            if (Gradient(area, around) is { } shade)
            {
                (gradient, plain, behindAt) = (true, true, i => shade(i % aw, i / aw));
                bg = shade(aw / 2, ah / 2);
            }
            else if (around.Count > 0 && around.Count(i => Distance(Pixel(area.Left + i % aw, area.Top + i / aw), strokes) < 40) < 0.05f * around.Count)
                (letters, bg) = (true, Average(around.Select(i => Pixel(area.Left + i % aw, area.Top + i / aw))));
        }

        var ink = new bool[aw * ah];
        for (int y = 0; y < ah; y++)
            for (int x = 0; x < aw; x++)
            {
                var c = Pixel(area.Left + x, area.Top + y);
                ink[y * aw + x] = letters ? Distance(c, strokes) < 60 : Distance(c, behindAt(y * aw + x)) > 40;
            }

        // Text over a watermark or across two fills: the page behind it is every flat area, whatever its colour.
        // What is neither flat nor the soft edge between two flat areas is ink.
        var (levels, ground) = gradient || letters ? ([], Enumerable.Repeat(-1, aw * ah).ToArray()) : FlatAreas(area, Math.Max(2, h / 7));
        SKColor At(int i) => Pixel(area.Left + i % aw, area.Top + i / aw);
        var inCore = new List<int>();
        for (int i = 0; i < own1.Length; i++) if (own1[i]) inCore.Add(i);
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
            var near = new bool[levels.Count];
            for (int i = 0; i < ink.Length; i++)
            {
                ink[i] = false;
                if (ground[i] >= 0) continue;
                var c = At(i);
                Array.Clear(near);
                for (int y = Math.Max(0, i / aw - soft); y <= Math.Min(ah - 1, i / aw + soft); y++)
                    for (int x = Math.Max(0, i % aw - soft); x <= Math.Min(aw - 1, i % aw + soft); x++)
                        if (ground[y * aw + x] >= 0) near[ground[y * aw + x]] = true;
                int count = 0, minR = 255, maxR = 0, minG = 255, maxG = 0, minB = 255, maxB = 0;
                for (int n = 0; n < near.Length; n++)
                {
                    if (!near[n]) continue;
                    var level = levels[n];
                    count++;
                    minR = Math.Min(minR, level.Red); maxR = Math.Max(maxR, level.Red);
                    minG = Math.Min(minG, level.Green); maxG = Math.Max(maxG, level.Green);
                    minB = Math.Min(minB, level.Blue); maxB = Math.Max(maxB, level.Blue);
                }
                ink[i] = count < 2 || !(c.Red >= minR - 20 && c.Red <= maxR + 20 && c.Green >= minG - 20 && c.Green <= maxG + 20 && c.Blue >= minB - 20 && c.Blue <= maxB + 20);
            }
            int Contrast(SKColor c)
            {
                int least = int.MaxValue;
                foreach (var l in levels) least = Math.Min(least, Distance(c, l));
                return least;
            }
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
        bool anyRule = Array.IndexOf(rule, true) >= 0;
        bool Clings(int p)
        {
            for (int d = -edge; d <= edge; d++)
                if (p % aw + d >= 0 && p % aw + d < aw && rule[p + d] || p / aw + d >= 0 && p / aw + d < ah && rule[p + d * aw]) return true;
            return false;
        }
        var text = new bool[aw * ah];
        var seen = new bool[aw * ah];
        var bounds = SKRectI.Empty;
        var colors = new List<SKColor>();
        var stack = new Stack<int>();
        var shape = new List<int>();
        bool InBox(int p) => area.Left + p % aw >= box.X1 && area.Left + p % aw < box.X2 && area.Top + p / aw >= box.Y1 && area.Top + p / aw < box.Y2;
        SKColor Strongest() => Average(colors.OrderByDescending(c => Distance(c, bg)).Take(Math.Max(1, colors.Count / (h < 30 ? 25 : 5))));
        // The colour of the letters, or a mix of it with the background.
        bool Mixed(int i, SKColor letter)
        {
            float dr = letter.Red - bg.Red, dg = letter.Green - bg.Green, db = letter.Blue - bg.Blue, all = dr * dr + dg * dg + db * db;
            if (!(all > 0)) return false;
            var c = At(i);
            float f = Math.Clamp(((c.Red - bg.Red) * dr + (c.Green - bg.Green) * dg + (c.Blue - bg.Blue) * db) / all, 0, 1);
            return f > 0.15f && Distance(c, new((byte)(bg.Red + f * dr), (byte)(bg.Green + f * dg), (byte)(bg.Blue + f * db))) < 40;
        }
        bool Blend(List<int> shape, SKColor letter)
        {
            int mixed = 0;
            foreach (int i in shape) if (Mixed(i, letter)) mixed++;
            return mixed > 0.6f * shape.Count;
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
            int inside = 0, own = 0;
            foreach (int p in shape) { if (any1[p]) inside++; if (own1[p]) own++; }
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
            if (anyRule && shape.TrueForAll(Clings)) continue;
            // Beside a small label lies the photo it is set on.
            if (plain && shape.Count(InBox) < 0.2f * shape.Count && colors.Count > 20 && !Blend(shape, Strongest())) continue;
            Take(shape);
        }

        // Letters that touch a picture or a drawing: what has their colour inside the line is a letter, unless it runs through.
        if (plain && colors.Count > 20)
        {
            var strong = Strongest();
            var left = new HashSet<int>();
            for (int i = 0; i < ink.Length; i++) if (ink[i] && !text[i] && !rule[i] && own1[i] && Mixed(i, strong)) left.Add(i);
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
        var mask = Near(text, aw, ah, fringe);
        for (int i = 0; i < mask.Length; i++) mask[i] = mask[i] && (!ink[i] || text[i]);

        // Soft remains of the letters that are neither ink nor clean page, a little farther out.
        int halo = flat ? levels.Count > 1 ? Math.Clamp(h / 3, 3, 6) : fringe + 1 : 0;
        var remains = Near(text, aw, ah, halo);
        for (int i = 0; i < mask.Length; i++) mask[i] = mask[i] || remains[i] && ground[i] < 0 && !ink[i] && any1[i];

        var patch = new SKColor[aw * ah]; // transparent
        // How much a clean pixel counts for the colour of one that is dx, dy away.
        int reach = Math.Clamp(h, 6, 14), span = 2 * reach + 1;
        float[] weight = new float[span * span], votes = new float[levels.Count];
        if (flat && levels.Count > 1)
            for (int dy = -reach; dy <= reach; dy++)
                for (int dx = -reach; dx <= reach; dx++) weight[(dy + reach) * span + dx + reach] = 1f / MathF.Pow(dx * dx + dy * dy, 1.5f);
        // How many clean pixels of each flat colour lie above and left of a place: says at once which colours a window holds.
        int tw = aw + 1;
        var counts = new int[flat && levels.Count > 1 ? levels.Count : 0][];
        for (int k = 0; k < counts.Length; k++)
        {
            var t = counts[k] = new int[tw * (ah + 1)];
            for (int y = 0; y < ah; y++)
                for (int x = 0; x < aw; x++)
                    t[(y + 1) * tw + x + 1] = t[y * tw + x + 1] + t[(y + 1) * tw + x] - t[y * tw + x] + (!mask[y * aw + x] && ground[y * aw + x] == k ? 1 : 0);
        }
        for (int y = 0; y < ah; y++)
            for (int x = 0; x < aw; x++)
            {
                if (!mask[y * aw + x]) continue;
                if (flat)
                {
                    // Flat colours: take the nearest clean pixel in any direction. Blending would smear the soft edges of nearby letters.
                    bool Clean(int cx, int cy) => cx >= 0 && cy >= 0 && cx < aw && cy < ah && !mask[cy * aw + cx] && ground[cy * aw + cx] >= 0;
                    SKColor? found = null;
                    if (levels.Count > 1)
                    {
                        // Near the edge of a watermark one pixel says little: all clean pixels around vote, the closest count most.
                        int x0 = Math.Max(0, x - reach), x1 = Math.Min(aw - 1, x + reach) + 1, y0 = Math.Max(0, y - reach), y1 = Math.Min(ah - 1, y + reach) + 1;
                        int best = -1, colours = 0;
                        for (int k = 0; k < counts.Length; k++)
                            if (counts[k][y1 * tw + x1] - counts[k][y0 * tw + x1] - counts[k][y1 * tw + x0] + counts[k][y0 * tw + x0] > 0)
                            {
                                colours++;
                                if (best < 0) best = k;
                            }
                        if (colours > 1) // only then the votes have to be counted
                        {
                            Array.Clear(votes);
                            for (int cy = y0; cy < y1; cy++)
                                for (int cx = x0; cx < x1; cx++)
                                    if (!mask[cy * aw + cx] && ground[cy * aw + cx] >= 0) votes[ground[cy * aw + cx]] += weight[(cy - y + reach) * span + cx - x + reach];
                            best = 0;
                            for (int k = 1; k < votes.Length; k++) if (votes[k] > votes[best]) best = k;
                        }
                        if (best >= 0) found = levels[best];
                    }
                    for (int d = 1; d < aw + ah && found == null; d++)
                    {
                        if (Clean(x - d, y)) found = Pixel(area.Left + x - d, area.Top + y);
                        else if (Clean(x + d, y)) found = Pixel(area.Left + x + d, area.Top + y);
                        else if (Clean(x, y - d)) found = Pixel(area.Left + x, area.Top + y - d);
                        else if (Clean(x, y + d)) found = Pixel(area.Left + x, area.Top + y + d);
                    }
                    patch[y * aw + x] = found ?? bg;
                    continue;
                }
                int l = x, r = x;
                bool Usable(int c) => !mask[y * aw + c] && !ink[y * aw + c];
                while (l >= 0 && !Usable(l)) l--;
                while (r < aw && !Usable(r)) r++;
                var a = l >= 0 ? Pixel(area.Left + l, area.Top + y) : bg;
                var b = r < aw ? Pixel(area.Left + r, area.Top + y) : bg;
                float f = r == l ? 0 : (x - l) / (float)(r - l);
                patch[y * aw + x] = new SKColor((byte)(a.Red + (b.Red - a.Red) * f), (byte)(a.Green + (b.Green - a.Green) * f), (byte)(a.Blue + (b.Blue - a.Blue) * f));
            }
        _boxes.Clear(); // what was counted on the page no longer holds
        for (int y = 0; y < ah; y++)
            for (int x = 0; x < aw; x++)
                if (patch[y * aw + x] is { Alpha: > 0 } c) { Set(area.Left + x, area.Top + y, c); _pixels[(area.Top + y) * bitmap.Width + area.Left + x] = c; }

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
                else if (!mask[y * aw + x]) patch[y * aw + x] = Pixel(area.Left + x, area.Top + y).WithAlpha(255);
        SKBitmap picture;
        if (crossed) picture = ToBitmap(patch, aw, ah, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        else
        {
            var solid = new SKColor[cover.Width * cover.Height];
            for (int y = 0; y < cover.Height; y++)
                Array.Copy(_pixels, (cover.Top + y) * bitmap.Width + cover.Left, solid, y * cover.Width, cover.Width);
            picture = ToBitmap(solid, cover.Width, cover.Height, SKColorType.Rgb888x, SKAlphaType.Opaque);
            area = cover;
        }

        SKRect Points(SKRectI r) => new(r.Left / scale, r.Top / scale, r.Right / scale, r.Bottom / scale);
        // Edges of letters are blended with the background; the most contrasting pixels show the real colour.
        // The thin strokes of small letters reach it in few places only.
        var color = letterColor ?? (colors.Count > 0 ? Strongest() : SKColors.Black);
        return new Erased(Points(bounds), color, picture, Points(area), plain);
    }

    /// Writes a pixel of the page. Straight into the memory of the picture where its form is known: asking the bitmap costs far more.
    void Set(int x, int y, SKColor c)
    {
        if (c.Alpha == 255 && bitmap.ColorType == SKColorType.Bgra8888)
            System.Runtime.InteropServices.Marshal.WriteInt32(bitmap.GetPixels() + y * bitmap.RowBytes + 4 * x, (int)(uint)c);
        else bitmap.SetPixel(x, y, c);
    }

    /// One call instead of one per pixel. The bytes of both colour types are red, green, blue and alpha or a filler.
    static SKBitmap ToBitmap(SKColor[] colors, int width, int height, SKColorType type, SKAlphaType alpha)
    {
        var bitmap = new SKBitmap(width, height, type, alpha);
        byte[] row = new byte[width * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                var c = colors[y * width + x];
                (row[4 * x], row[4 * x + 1], row[4 * x + 2], row[4 * x + 3]) = (c.Red, c.Green, c.Blue, type == SKColorType.Rgb888x ? (byte)255 : c.Alpha);
            }
            System.Runtime.InteropServices.Marshal.Copy(row, 0, bitmap.GetPixels() + y * bitmap.RowBytes, row.Length);
        }
        return bitmap;
    }
}
