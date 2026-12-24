using System.Globalization;
using System.Text;
using SkiaSharp;

namespace PdfTranslator;

/// <summary>
/// Dense pages are asked for in parts that run at the same time: one long reply would take minutes.
/// A form shown twice on a page is translated once.
/// </summary>
static class PageParts
{
    const int MaxLines = 130, MaxLetters = 700;

    /// Splits the lines of a page along empty strips, best along table rules, so no cell or paragraph is cut.
    public static List<List<int>> Split(IReadOnlyList<Line> lines, IReadOnlyList<int> ids, Raster page)
    {
        if (ids.Count <= MaxLines) return [ids.ToList()];
        var boxes = ids.ToDictionary(i => i, i => lines[i].Box);
        float typical = boxes.Values.Select(b => b.Height).Order().ElementAt(ids.Count / 2);
        // The label of a merged cell can be as tall as half the table: it goes to one side and does not block the cut.
        // The same for a label written downwards with one or two letters per line: all of it goes to the side of its middle.
        var tall = new HashSet<int>(ids.Where(i => lines[i].Angle != 0 || boxes[i].Height > 4 * typical && boxes[i].Height > boxes[i].Width));
        foreach (var stack in Stacks(boxes))
        {
            var whole = stack.Select(i => boxes[i]).Aggregate(SKRect.Union);
            foreach (int i in stack) { boxes[i] = whole; tall.Add(i); }
        }
        var solid = ids.Where(i => !tall.Contains(i)).ToList();
        if (solid.Count < 2) return [ids.ToList()];
        var region = ids.Select(i => boxes[i]).Aggregate(SKRect.Union);

        (float Score, float At, bool Vertical)? best = null;
        foreach (bool vertical in new[] { true, false })
        {
            float reach = float.MinValue;
            int before = 0;
            foreach (int i in solid.OrderBy(i => vertical ? boxes[i].Left : boxes[i].Top))
            {
                var (from, to) = vertical ? (boxes[i].Left, boxes[i].Right) : (boxes[i].Top, boxes[i].Bottom);
                float gap = from - reach, share = Math.Min(before, solid.Count - before) / (float)solid.Count;
                if (before > 0 && gap > 0.5f && share > 0.12f)
                {
                    var strip = vertical ? new SKRect(reach, region.Top, from, region.Bottom) : new SKRect(region.Left, reach, region.Right, from);
                    // Side by side only for separate drawings: the columns of one table belong together.
                    bool clear = gap > 2.5f * typical && !(vertical && page.HasRule(strip, false)), ruled = !vertical && page.HasRule(strip, false, 0.6f);
                    float score = (clear ? 2 : ruled ? 1 : 0) + share + Math.Min(gap / (20 * typical), 0.3f);
                    if ((clear || !vertical) && (best is null || score > best.Value.Score)) best = (score, (reach + from) / 2, vertical);
                }
                before++;
                reach = Math.Max(reach, to);
            }
        }
        if (best is not { } cut) return [ids.ToList()];
        var halves = ids.ToLookup(i => (cut.Vertical ? boxes[i].MidX : boxes[i].MidY) < cut.At);
        return [.. Split(lines, halves[true].ToList(), page), .. Split(lines, halves[false].ToList(), page)];
    }

    static List<List<int>> Stacks(Dictionary<int, SKRect> boxes)
    {
        var result = new List<List<int>>();
        var narrow = boxes.Where(b => b.Value.Width < 2.2f * b.Value.Height).OrderBy(b => b.Value.Top).ToList();
        var used = new HashSet<int>();
        foreach (var (start, _) in narrow)
        {
            if (!used.Add(start)) continue;
            var stack = new List<int> { start };
            foreach (var (i, box) in narrow)
            {
                var last = boxes[stack[^1]];
                if (used.Contains(i) || Math.Abs(box.MidX - last.MidX) > 0.6f * last.Height || box.Top < last.MidY || box.Top - last.Bottom > 0.6f * last.Height) continue;
                stack.Add(i); used.Add(i);
            }
            if (stack.Count >= 4) result.Add(stack);
        }
        return result;
    }

    /// What two lines with the same text share, however the text was spaced.
    public static string Key(Line l) => string.Concat(l.Text.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c)));

    /// Parts that mostly repeat what other parts say wait for those and reuse their translation.
    public static (List<List<int>> First, List<List<int>> Repeats) FindRepeats(IReadOnlyList<Line> lines, List<List<int>> parts)
    {
        var first = new List<List<int>>();
        var repeats = new List<List<int>>();
        var known = new HashSet<string>();
        foreach (var part in parts.OrderByDescending(p => p.Count))
        {
            var words = part.Where(i => lines[i].Text.Any(char.IsLetter)).ToList();
            if (words.Count(i => known.Contains(Key(lines[i]))) > 0.5f * words.Count) { repeats.Add(part); continue; }
            first.Add(part);
            known.UnionWith(words.Select(i => Key(lines[i])));
        }
        return (first, repeats);
    }

    /// Finds the blocks of a finished reply again in other lines. All lines of a block must be there, close together.
    public static List<TextBlockResult> Reuse(IReadOnlyList<Line> lines, IEnumerable<TextBlockResult> done, IEnumerable<int> part) =>
        Find(lines, done.Where(b => !b.Text.Contains("<s") && !b.Text.Contains("<f") && b.Lines.All(i => i >= 0 && i < lines.Count))
            .Select(b => (b.Lines.Select(i => Key(lines[i])).ToArray(), b.Align, b.Text)), part);

    /// Finds translated blocks, known by the keys of their lines, in these lines.
    public static List<TextBlockResult> Find(IReadOnlyList<Line> lines, IEnumerable<(string[] Keys, string Align, string Text)> known, IEnumerable<int> part)
    {
        var free = part.GroupBy(i => Key(lines[i])).ToDictionary(g => g.Key, g => g.ToList());
        var found = new List<TextBlockResult>();
        foreach (var block in known.OrderByDescending(b => b.Keys.Length))
        {
            var keys = block.Keys;
            if (keys.Length == 0 || !free.TryGetValue(keys[0], out var starts)) continue;
            foreach (int start in starts.ToList())
            {
                var match = new List<int> { start };
                foreach (string key in keys.Skip(1))
                {
                    var near = lines[match[^1]].Box;
                    int next = free.GetValueOrDefault(key, []).Where(i => !match.Contains(i) && Near(near, lines[i].Box))
                        .OrderBy(i => Math.Abs(lines[i].Box.MidY - near.MidY) + Math.Abs(lines[i].Box.Left - near.Left)).DefaultIfEmpty(-1).First();
                    if (next < 0) break;
                    match.Add(next);
                }
                if (match.Count < keys.Length) continue;
                found.Add(new([.. match], block.Align, block.Text));
                foreach (var (key, i) in keys.Zip(match)) free[key].Remove(i);
            }
        }
        return found;

        static bool Near(SKRect a, SKRect b) =>
            Math.Max(a.Top, b.Top) - Math.Min(a.Bottom, b.Bottom) < 2 * a.Height && Math.Max(a.Left, b.Left) - Math.Min(a.Right, b.Right) < 3 * a.Height;
    }

    /// Strips of a picture page, cut where no letter is hit. One strip when there is not much text.
    public static List<(int Top, int Bottom)> Strips(Raster page)
    {
        int height = page.Bitmap.Height;
        var (letters, blocked) = page.Letters();
        int parts = Math.Min(6, (int)MathF.Ceiling(letters.Count / (float)MaxLetters));
        var cuts = new List<int> { 0 };
        letters.Sort();
        for (int n = 1; n < parts; n++)
        {
            int ideal = letters[letters.Count * n / parts], reach = Math.Max(40, height / parts / 3);
            var best = (Length: 0, Middle: 0);
            for (int y = Math.Max(cuts[^1] + 60, ideal - reach), run = 0; y < Math.Min(height - 60, ideal + reach); y++)
            {
                run = blocked[y] ? 0 : run + 1;
                if (run > best.Length) best = (run, y - run / 2);
            }
            if (best.Length >= 4) cuts.Add(best.Middle);
        }
        cuts.Add(height);
        return cuts.Zip(cuts.Skip(1)).ToList();
    }
}
