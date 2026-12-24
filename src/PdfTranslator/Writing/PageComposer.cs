using System.Text;
using System.Text.RegularExpressions;
using SkiaSharp;

namespace PdfTranslator;

/// <summary>
/// Sets the new text of one page. It first decides for every text where it stands and how it looks, then finds the room for it.
/// </summary>
/// <param name="canvas">page of the new text layer</param>
sealed class PageComposer(PageWork p, SKCanvas canvas, ReviewList review)
{
    /// Every text of the page with its translation as it was set, for the check of the recurring terms.
    public readonly List<(string Source, string Result)> Set = [];
    readonly List<Placed> _placed = [];
    readonly List<Line> _kept = []; // lines that stay as they are
    readonly HashSet<int> _used = []; // lines that the reply mentions
    SKRect _bounds; // around all upright text of the page

    public void Compose()
    {
        p.Remove.UnionWith(p.Invisible);
        string unseen = string.Concat(p.Letters.Where(l => p.Invisible.Contains(l.TextSequence)).Select(l => l.Value)).Trim();
        if (unseen.Any(char.IsLetter)) Warn(unseen, "cannot be seen on the page (it is covered, outside the page or on a layer that is switched off): removed, not translated");
        // One letter per line, each turned differently: text that follows a curve. It cannot be set again along the curve.
        var curved = p.Lines.Where(l => l.Angle != 0 && l.Text.Trim().Length == 1 && char.IsLetter(l.Text.Trim(), 0)).ToList();
        if (curved.Count >= 5 && curved.Select(l => l.Angle).Distinct().Count() >= 3) Warn(string.Concat(curved.Select(l => l.Text.Trim())), "follows a curve, letter by letter: left as it is");
        PlaceBlocks();
        KeepTheRest();
        int fromText = _placed.Count;
        PlacePictureTexts(fromText);
        EvenLook.Colors(_placed, fromText, p.Clean.Scale);
        EvenLook.Sizes(_placed, _placed.Count - fromText);
        SetTexts();
    }

    /// The translated blocks of the text layer.
    void PlaceBlocks()
    {
        foreach (var block in p.Text.Blocks)
        {
            var lines = block.Lines.Where(i => i >= 0 && i < p.Lines.Count && !p.Cut.Contains(i) && _used.Add(i)).Select(i => p.Lines[i]).ToList();
            if (lines.Count == 0) continue;
            string source = string.Join(" ", lines.Select(l => l.Text));
            if (string.IsNullOrWhiteSpace(block.Text)) { _kept.AddRange(lines); continue; }

            bool rtl = PageText.IsRtl(block.Text), turned = rtl != PageText.IsRtl(source);
            // A paragraph changes sides with its script. A short label stays where it is: it may belong to a drawing.
            string align = turned && lines.Count > 1 && block.Align != "center" ? rtl ? "right" : "left" : block.Align;
            var dominant = lines.SelectMany(l => l.Runs).Where(r => r.Math is null).DefaultIfEmpty(lines[0].Runs[0]).GroupBy(r => r.Style).MaxBy(g => g.Sum(r => r.Text.Length))!.Key;
            var box = Around(lines.Select(l => l.Box).ToList(), align);
            var underlines = lines.Where(l => l.Angle == 0).Select(l => p.Clean.FindUnderline(l.Box, l.Baseline)).OfType<Raster.Underline>().ToList();
            if (underlines.Count < lines.Count) underlines.Clear(); // only part of the text is underlined: the style of each passage tells
            foreach (var u in underlines) Cover(u.Rect, u.Background);
            if (underlines.Count == 0) foreach (var l in lines) CoverUnderlines(l);
            float pitch = lines.Count > 1 ? (lines.Max(l => l.Baseline) - lines.Min(l => l.Baseline)) / (lines.Count - 1) : 0;
            float leading = pitch > 0 ? Math.Clamp(pitch / lines.Max(l => l.Dominant.Size), 1.05f, 1.6f) : 1.17f;
            // Text without a tag has the style of the first line, but only tags tell that there is more than one style.
            var plain = block.Text.Contains("<s") ? lines[0].Dominant : dominant;
            var formulas = lines.SelectMany(l => l.Formulas).ToDictionary(m => m.Id);
            var runs = StyleTags.Parse(block.Text, p.Styles, plain, formulas);
            foreach (var m in formulas.Values.Where(m => runs.All(r => r.Math != m)).ToList())
            {
                Warn(source, "lost the place of a formula in the translation, it was added at the end");
                runs.Add(new(" ", plain)); runs.Add(new(m.Text, plain, m));
            }
            if (underlines.Count > 0) runs = runs.Select(r => r with { Style = r.Style with { Underlined = false } }).ToList();
            // Straight on both sides: all lines but the last end at the same place.
            // LaTeX lets hyphens and commas stick out a little.
            float em = dominant.Size, edge = lines.Select(l => l.Box.Right).Order().ElementAt(lines.Count / 2);
            bool justify = lines.Count >= 4 && lines[0].Angle == 0 && block.Align != "center" && lines.SkipLast(1).All(l => Math.Abs(l.Box.Right - edge) < 0.6f * em)
                && lines.SkipLast(1).Count(l => Math.Abs(l.Box.Right - edge) < 1.2f) >= 0.6f * (lines.Count - 1) && lines.Skip(1).All(l => Math.Abs(l.Box.Left - box.Left) < 1.2f);
            if (justify)
            {
                box.Right = edge;
                float indent = lines[0].Box.Left - lines[1].Box.Left;
                if (indent > 0.5f * em && indent < 4 * em && align == "left" && !rtl) runs.Insert(0, new("", plain, new Formula(0, "", new(0, 0, indent, 0), 0, [])));
            }
            float hang = align == "left" && !rtl && lines[0].Angle == 0 ? ListIndent(lines, runs, em) : 0;
            _placed.Add(new(runs, box, lines[0].Angle, align, lines.Count, leading, source, underlines.FirstOrDefault(), justify, hang));
            foreach (var l in lines) { p.Remove.UnionWith(l.Sequences); CoverFormulas(l); }
        }
    }

    /// Lines that are not translated.
    void KeepTheRest()
    {
        var forgotten = Enumerable.Range(0, p.Lines.Count).Where(i => !_used.Contains(i)).ToList();
        _kept.AddRange(forgotten.Select(i => p.Lines[i]));
        foreach (int i in forgotten.Where(i => !p.Cut.Contains(i) && p.Lines[i].Text.Any(char.IsLetter)))
            Warn(p.Lines[i].Text, "was not translated");

        // One drawing command can hold a translated and a _kept line, like "Date: ____ (dd/mm)". It is removed whole, so the _kept part is set again.
        var again = new HashSet<int>();
        for (bool more = true; more;)
        {
            more = false;
            for (int i = 0; i < p.Lines.Count; i++)
            {
                var l = p.Lines[i];
                if (again.Contains(i) || !_kept.Contains(l) || !l.Sequences.Overlaps(p.Remove)) continue;
                again.Add(i); _kept.Remove(l); p.Remove.UnionWith(l.Sequences); more = true;
                CoverUnderlines(l); CoverFormulas(l);
                _placed.Add(new(l.Runs, l.Box, l.Angle, "left", 1, 1.17f, l.Text));
            }
        }
    }

    /// Texts that the model found in pictures. The old ones are painted over here.
    void PlacePictureTexts(int textBlocks)
    {
        foreach (var item in p.Images.Items.Where(i => !string.IsNullOrWhiteSpace(i.Text)))
        {
            // The shadow of a heading is a picture of the same words behind the real text: it goes when the heading goes.
            var area = item.Lines.Select(l => new SKRect(l.X1 / p.Clean.Scale, l.Y1 / p.Clean.Scale, l.X2 / p.Clean.Scale, l.Y2 / p.Clean.Scale)).DefaultIfEmpty().Aggregate(SKRect.Union);
            if (p.Logos.Any(l => l.Contains(area.MidX, area.MidY))) continue;
            bool Shadows(string text, SKRect box) => Letters(text) == Letters(item.Source) && SKRect.Intersect(box, area) is var i && i.Width * i.Height > 0.4f * Math.Min(box.Width * box.Height, area.Width * area.Height);
            if (p.Lines.Any(l => _kept.Contains(l) && Shadows(l.Text, l.Box))) continue;
            bool shadow = _placed.Take(textBlocks).Any(t => Shadows(t.Source, t.Box));

            var erased = item.Lines.Select(l => p.Clean.EraseLine(l, item.Lines)).OfType<Raster.Erased>().ToList();
            float tallest = item.Lines.Select(l => l.Y2 - l.Y1).DefaultIfEmpty().Max() / p.Clean.Scale;
            if (erased.Count == 0) { Warn(item.Source, "was not found at the position the model gave, left as is"); continue; }
            foreach (var e in erased)
            {
                using var image = SKImage.FromBitmap(e.Patch);
                canvas.DrawImage(image, e.PatchRect, new SKSamplingOptions(SKFilterMode.Nearest));
                e.Patch.Dispose();
            }
            if (erased.Any(e => !e.Plain)) Warn(item.Source, "sits on a busy picture, check the background");
            if (shadow) continue;
            float size = Math.Max(4, Math.Min(tallest * 1.05f, erased.Max(e => e.Ink.Height)) / InkHeight(item.Source));
            var style = new TextStyle("Arial", size, erased.MaxBy(e => e.Ink.Width)!.Color, item.Bold, false, false);
            _placed.Add(new([new(item.Text, style)], Around(erased.Select(e => e.Ink).ToList(), item.Align), 0, item.Align, erased.Count, 1.17f, item.Source));
        }
    }

    void SetTexts()
    {
        _bounds = _placed.Where(t => t.Angle == 0).Select(t => t.Box).Concat(_kept.Where(l => l.Angle == 0).Select(l => l.Box)).DefaultIfEmpty().Aggregate(SKRect.Union);
        // Try every text on its own first. Neighbours of the same size then share the smallest result, so a list does not mix sizes.
        var room = _placed.Select(t => Room(t, [])).ToList();
        var factor = _placed.Select((t, i) => TextLayout.Fit(t.Runs, t.Box, room[i], t.Align, t.Leading, t.LineCount, hang: t.Hang) is { Fits: true } f ? f.Layout.Factor : 1).ToList();
        var shared = EvenLook.ShareSizes(_placed, factor);

        // Every original position is an obstacle for the others; so is everything already set.
        var occupied = new List<SKRect>();
        for (int n = 0; n < _placed.Count; n++)
        {
            var t = _placed[n];
            var (layout, box, fits) = TextLayout.Fit(t.Runs, t.Box, Room(t, occupied), t.Align, t.Leading, t.LineCount, shared[n], t.Hang);
            SKRect area;
            canvas.Save();
            if (!fits && Upright(t, occupied) is { } up)
            {
                // A narrow, tall cell held vertical Japanese or one word per line: turn the text instead of breaking words.
                (fits, layout, area) = (true, up.Layout, up.Space);
                canvas.Translate(area.Left, area.Bottom);
                canvas.RotateDegrees(-90);
                TextLayout.Draw(canvas, up.Layout, up.Box, up.Box, "center", true, null);
            }
            else
            {
                canvas.RotateDegrees(t.Angle);
                area = TextLayout.Draw(canvas, layout, t.Box, box, t.Align, t.Middle, t.Underline, p.Marks, t.Justify);
            }
            canvas.Restore();
            if (t.Angle == 0) occupied.Add(area);

            if (!fits) Warn(t.Source, "does not fit even at the smallest size");
            else if (layout.Factor < 0.7f) Warn(t.Source, $"was reduced to {layout.Factor:P0} of its size");
            if (TextLayout.MissingGlyphs(t.Runs)) Warn(t.Source, "needs a font that is not installed");
            string result = string.Concat(t.Runs.Select(r => r.Text));
            if (!SameNumbers(t.Source, result)) Warn(t.Source, $"has different numbers in the translation: \"{result}\"");
            Set.Add((t.Source, result));
        }
    }

    SKRect Room(Placed t, List<SKRect> taken, bool sideways = false)
    {
        if (t.Angle != 0) return t.Box;
        // The lines of a long paragraph keep a visible distance to text beside them.
        float apart = t.LineCount >= 4 ? 0.9f * t.Runs.Max(r => r.Style.Size) : 0;
        var others = _kept.Select(l => Placed.Turned(l.Box, l.Angle)).Concat(_placed.Where(o => o != t).Select(o => o.OnPage)).OfType<SKRect>().Concat(taken).Where(o => !Overlaps(o, t.Box))
            .Select(o => o.Left > t.Box.Right ? new SKRect(Math.Max(t.Box.Right, o.Left - apart), o.Top, o.Right, o.Bottom) : o).ToList();
        float side = Math.Max(t.Box.Width * 0.6f, t.Box.Height * 5), more = Math.Max(t.Box.Height * 0.5f, t.Runs.Max(r => r.Style.Size) * 1.3f);
        if (sideways) return p.Clean.Grow(t.Box, t.Box.Width, 2 * t.Box.Height, t.Box.Width, 2 * t.Box.Height, others);
        float margin = Math.Max(p.Width * 0.01f, _bounds.Left); // keep the page's own margin
        float right = Math.Clamp(Math.Max(_bounds.Right, p.Width - margin) - t.Box.Right, 0, side);
        // A paragraph with straight edges fills a column: more width would close the gap to the next one.
        if (t.Justify) (side, right) = (0, 0);
        return p.Clean.Grow(t.Box, t.Align == "left" ? 0 : side, t.Middle ? more : 0, t.Align == "right" ? 0 : right, more, others);
    }

    (TextLayout.Laid Layout, SKRect Box, SKRect Space)? Upright(Placed t, List<SKRect> taken)
    {
        if (t.Angle != 0 || t.Runs.Any(r => r.Math != null || r.Text.Any(c => c >= 0x2E80))) return null;
        var space = Room(t, taken, sideways: true);
        if (space.Height < 1.5f * space.Width) return null;
        var turned = new SKRect(0, 0, space.Height, space.Width);
        var runs = t.Runs.Select(r => r with { Text = r.Text.Replace('\n', ' ') }).ToList();
        var (layout, _, fits) = TextLayout.Fit(runs, turned, turned, "center", 1.1f, 1);
        return fits ? (layout, turned, space) : null;
    }

    void Cover(SKRect rect, SKColor color)
    {
        using var paint = new SKPaint { Color = color };
        canvas.DrawRect(rect, paint);
    }

    void CoverUnderlines(Line l)
    {
        foreach (var u in l.Underlines)
            if (p.Clean.Plain(l.Box) is { } color) Cover(new(u.Left - 0.5f, u.Top - 0.4f, u.Right + 0.5f, u.Bottom + 0.4f), color);
    }

    /// Fraction bars and roots are lines on the page. They move with the formula.
    void CoverFormulas(Line l)
    {
        foreach (var m in l.Formulas)
            if (p.Clean.HasInk(m.Box, m.Box) && p.Clean.Plain(m.Box) is { } color) Cover(m.Box, color);
    }

    /// Where a block starts: a check box or bullet drawn in front of the first line belongs to the page, not to the text.
    SKRect Around(List<SKRect> lines, string align)
    {
        var all = lines.Aggregate(SKRect.Union);
        var first = lines.MinBy(l => l.Top);
        var before = new SKRect(all.Left, first.Top + first.Height * 0.15f, first.Left - 0.5f, first.Bottom - first.Height * 0.15f);
        if (align == "left" && lines.Count > 1 && first.Left - all.Left > 1 && p.Clean.HasInk(before, first)) all.Left = first.Left;
        if (align == "left" && p.Clean.CheckBox(all, first.Height) is { } edge)
        {
            all.Left = Math.Max(all.Left, edge + 0.15f * first.Height);
            all.Right = Math.Max(all.Right, all.Left + first.Height);
        }
        return all;
    }

    static string Letters(string s) => string.Concat(s.Normalize(NormalizationForm.FormC).Where(char.IsLetterOrDigit)).ToLowerInvariant();

    static bool Overlaps(SKRect a, SKRect b)
    {
        var i = SKRect.Intersect(a, b);
        return i.Width > 0.5f && i.Height > 0.5f;
    }

    /// Height of a printed line as a share of the font size, judged from the letters in it.
    static float InkHeight(string text)
    {
        string plain = text.Normalize(NormalizationForm.FormD);
        bool cjk = text.Any(c => c >= 0x2E80), marks = plain.Any(c => c is >= '\u0300' and <= '\u0322');
        bool below = plain.Any(c => "gjpqy,;()\u0323".Contains(c));
        return Math.Max(cjk ? 0.92f : 0, (marks ? 0.92f : 0.73f) + (below ? 0.21f : 0));
    }

    /// Keeps the space between a list mark and its words. Returns how far the lines after the first are moved in.
    static float ListIndent(List<Line> lines, List<Run> runs, float em)
    {
        if (lines[0].TextStart is not { } start || runs.Count == 0 || runs[0].Math != null || runs.Any(r => r.Text.Contains('\n'))) return 0;
        // The mark can be a passage of its own, in the font for symbols.
        var mark = PageText.Bullet.Match(string.Concat(runs.TakeWhile(r => r.Math is null).Select(r => r.Text)));
        if (!mark.Success) return 0;
        float gap = start - lines[0].Box.Left, hang = lines.Count > 1 ? lines.Skip(1).Min(l => l.Box.Left) - lines[0].Box.Left : gap;
        if (gap > 5 * em || hang > 5 * em) return 0;
        string sign = mark.Value.TrimEnd();
        if (runs[0].Text.Length >= sign.Length)
        {
            float space = gap - TextLayout.Width(runs[0] with { Text = sign });
            string rest = runs[0].Text[sign.Length..].TrimStart();
            if (space > 0.1f * em)
            {
                if (rest.Length == 0 && runs.Count > 1) runs[1] = runs[1] with { Text = runs[1].Text.TrimStart() };
                var style = runs[0].Style;
                runs[0] = runs[0] with { Text = sign };
                runs.Insert(1, new("", style, new Formula(0, "", new(0, 0, space, 0), 0, [])));
                if (rest.Length > 0) runs.Insert(2, new(rest, style));
            }
        }
        return hang > 0.3f * em ? hang : 0;
    }

    static readonly string[][] SmallNumbers = [["1", "one", "once", "first", "single"], ["2", "two", "twice", "second", "both"], ["3", "three", "third"], ["4", "four"], ["5", "five", "fifth"]];

    /// "1 time" may become "once". Everything else must match.
    internal static bool SameNumbers(string source, string result)
    {
        // Arabic, Hindi or Thai digits count as their value.
        static HashSet<string> Numbers(string s) => Regex.Matches(s.Normalize(NormalizationForm.FormKC), @"\d+").Select(m => string.Concat(m.Value.Select(c => (int)char.GetNumericValue(c)))).ToHashSet();
        HashSet<string> a = Numbers(source), b = Numbers(result);
        a.RemoveWhere(n => !b.Contains(n) && SmallNumbers.Any(w => w[0] == n && w.Skip(1).Any(x => Regex.IsMatch(result, $@"\b{x}\b", RegexOptions.IgnoreCase))));
        return a.SetEquals(b);
    }

    void Warn(string text, string problem) => review.Add(p.Number, text, problem);
}
