using System.Collections.Concurrent;
using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace PdfTranslator;

/// <summary>Wraps styled text into a box, reduces its size until it fits, and draws it.</summary>
static class TextLayout
{
    sealed record Piece(string Text, TextStyle Style, SKTypeface Face, bool BreakBefore, bool NewLine, Formula? Math = null);
    public sealed record Item(string Text, TextStyle Style, SKTypeface Face, float X, float Width, Formula? Math);
    /// <param name="Top">from the top of the text</param><param name="Above">extra height for a tall formula</param>
    public sealed record Row(List<Item> Items, float Width, float Top, float Above, float Height, bool Last);
    public sealed record Laid(List<Row> Lines, float Factor, float LineHeight, float Height);
    /// What the page needs to know about text that was set: where links went, and where formulas have to be drawn.
    public sealed class Marks
    {
        public readonly List<(int Link, SKRect Rect)> Links = [];
        public readonly List<(Formula Formula, float X, float Baseline, float Scale)> Formulas = [];
    }

    static readonly ConcurrentDictionary<(string, bool, bool, bool, bool, int), SKTypeface> Faces = new();
    /// PDFs name fonts without spaces: "ComicSansMS" is the family "Comic Sans MS".
    static readonly Dictionary<string, string> Families = SKFontManager.Default.FontFamilies.GroupBy(Compact).ToDictionary(g => g.Key, g => g.First());
    static string Compact(string name) => name.Replace(" ", "").Replace("-", "").ToLowerInvariant();
    // A shaper works in a buffer of its own, so every thread has its shapers.
    [ThreadStatic] static Dictionary<nint, SKShaper>? _shapers;
    static SKShaper Shaper(SKTypeface face)
    {
        var shapers = _shapers ??= [];
        if (!shapers.TryGetValue(face.Handle, out var shaper)) shapers[face.Handle] = shaper = new SKShaper(face);
        return shaper;
    }

    public static bool MissingGlyphs(IEnumerable<Run> runs) =>
        runs.Any(r => r.Math is null && r.Text.EnumerateRunes().Any(c => c.Value > 32 && c.Value != 0x200B && !Has(Face(r.Style, c.Value), c.Value)));

    /// macOS has a "Last Resort" font that answers for every character with a placeholder box.
    static bool Has(SKTypeface face, int rune) { if (face.FamilyName.Contains("LastResort") || face.FamilyName.Contains("Last Resort")) return false; using var font = new SKFont(face); return font.ContainsGlyph(rune); }

    /// Original font if installed and able to show the character, else a common sans or serif, else any font that can.
    static SKTypeface Face(TextStyle s, int rune) => Faces.GetOrAdd((s.Font, s.Bold, s.Italic, s.Serif, s.Mono, rune), _ =>
    {
        var fontStyle = new SKFontStyle(s.Bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal, SKFontStyleWidth.Normal,
            s.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
        string[] common = s.Mono ? ["Courier New", "Menlo", "Noto Sans Mono", "Liberation Mono", "DejaVu Sans Mono"] : s.Serif ? ["Times New Roman", "Noto Serif", "Liberation Serif"] : ["Arial", "Noto Sans", "Liberation Sans", "DejaVu Sans"];
        foreach (string family in common.Prepend(Families.GetValueOrDefault(Compact(s.Font), s.Font)).Where(f => f.Length > 0))
        {
            var face = SKFontManager.Default.MatchFamily(family, fontStyle);
            if (face != null && Has(face, rune)) return face;
        }
        string[] symbols = ["Zapf Dingbats", "Apple Symbols", "Segoe UI Symbol", "Noto Sans Symbols", "Noto Sans Symbols 2", "Noto Sans Symbols2"];
        return new[] { SKFontManager.Default.MatchCharacter(null, fontStyle, null, rune), SKFontManager.Default.MatchCharacter(rune) }
            .Concat(symbols.Select(f => SKFontManager.Default.MatchFamily(f)))
            .FirstOrDefault(f => f != null && Has(f, rune)) ?? SKTypeface.Default;
    });

    static bool IsCjk(int c) => c is >= 0x2E80 and <= 0x9FFF or >= 0xAC00 and <= 0xD7AF or >= 0xF900 and <= 0xFAFF or >= 0xFF00 and <= 0xFFEF or >= 0x20000 and <= 0x3FFFF;
    static bool NeedsShaping(string s) => s.Any(c => c is >= '\u0590' and <= '\u109F' or >= '\u1780' and <= '\u17FF' or >= '\uFB1D' and <= '\uFEFC');
    const string NoLineStart = "、。，．・：；？！）」』】〕》〉ー々,.:;?!)]}%";

    /// Thai, Lao, Burmese and Khmer have no spaces between words. The model marks the words with zero-width spaces.
    static bool IsUnspaced(int c) => c is >= 0x0E00 and <= 0x0EFF or >= 0x1000 and <= 0x109F or >= 0x1780 and <= 0x17FF;

    static float Measure(string text, TextStyle s, SKTypeface face, float factor)
    {
        using var font = new SKFont(face, s.Size * factor);
        return NeedsShaping(text) ? Shaper(face).Shape(text, font).Width : font.MeasureText(text);
    }

    public static float Width(Run run) => Split([run]).Sum(p => Measure(p.Text, p.Style, p.Face, 1));

    /// Splits runs into unbreakable pieces, each with a single font.
    static List<Piece> Split(IEnumerable<Run> runs)
    {
        var pieces = new List<Piece>();
        bool breakNext = false, newLine = false;
        foreach (var given in runs)
        {
            if (given.Math != null) { pieces.Add(new("", given.Style, SKTypeface.Default, breakNext, newLine, given.Math)); breakNext = newLine = false; continue; }
            // One font per passage: when the original font lacks a letter of the new language, do not mix two fonts within words.
            var own = Face(given.Style, 'a');
            var run = given.Text.EnumerateRunes().All(r => r.Value <= 32 || !System.Text.Rune.IsLetter(r) || IsCjk(r.Value) || Has(own, r.Value))
                ? given : given with { Style = given.Style with { Font = "" } };
            var current = new System.Text.StringBuilder();
            SKTypeface? face = null;
            void Flush(bool thenBreak)
            {
                if (current.Length > 0)
                {
                    pieces.Add(new(current.ToString(), run.Style, face!, breakNext, newLine));
                    current.Clear(); breakNext = newLine = false;
                }
                breakNext |= thenBreak;
            }
            foreach (var rune in run.Text.EnumerateRunes())
            {
                if (rune.Value == '\n') { Flush(false); newLine = true; continue; }
                if (rune.Value == 0x200B) { Flush(true); continue; }
                if (rune.Value is < 32 or 0xAD) continue; // a soft hyphen is a hint, not a letter
                var f = rune.Value == ' ' ? face ?? Face(run.Style, ' ') : Face(run.Style, rune.Value);
                if (IsCjk(rune.Value) && !NoLineStart.Contains(rune.ToString())) Flush(true);
                else if (face != null && f.Handle != face.Handle) Flush(false);
                face = f;
                current.Append(rune.ToString());
                if (rune.Value == ' ') Flush(true);
                else if (IsCjk(rune.Value)) breakNext |= false;
            }
            Flush(run.Text.Length > 0 && IsCjk(run.Text[^1]));
        }
        return pieces;
    }

    /// Without word marks there is nowhere to break: then between syllables, before a leading vowel or after a finished letter.
    static List<Piece> BreakSyllables(List<Piece> pieces) => pieces.SelectMany(p =>
    {
        if (p.Math != null || p.Text.Length < 12 || !p.Text.Any(c => IsUnspaced(c))) return [p];
        var parts = new List<Piece>();
        var current = new System.Text.StringBuilder();
        foreach (string cluster in System.Globalization.StringInfo.GetTextElementEnumerator(p.Text) is var e ? Each(e) : [])
        {
            if (current.Length >= 6 && "เแโใไເແໂໃໄ".Contains(cluster[0])) { parts.Add(p with { Text = current.ToString(), BreakBefore = parts.Count > 0 || p.BreakBefore, NewLine = parts.Count == 0 && p.NewLine }); current.Clear(); }
            current.Append(cluster);
        }
        parts.Add(p with { Text = current.ToString(), BreakBefore = parts.Count > 0 || p.BreakBefore, NewLine = parts.Count == 0 && p.NewLine });
        return parts;
        static IEnumerable<string> Each(System.Globalization.TextElementEnumerator e) { while (e.MoveNext()) yield return e.GetTextElement(); }
    }).ToList();

    static Laid Wrap(List<Piece> pieces, float width, float factor, float leading, float hang = 0)
    {
        var lines = new List<(List<Item> Items, float Width, bool Last)>();
        var line = new List<Item>();
        float x = 0, inked = 0, tallest = 0;
        void End(bool last) { lines.Add((line, inked, last)); line = []; inked = 0; x = last ? 0 : hang * factor; }

        for (int i = 0; i < pieces.Count;)
        {
            // A word can span several pieces when its style or font changes in the middle.
            int j = i + 1;
            while (j < pieces.Count && !pieces[j].BreakBefore && !pieces[j].NewLine) j++;
            float Width(Piece p, string text) => p.Math != null ? p.Math.Box.Width * factor : Measure(text, p.Style, p.Face, factor);
            var word = pieces.GetRange(i, j - i).Select(p => (p, w: Width(p, p.Text), ink: Width(p, p.Text.TrimEnd()))).ToList();
            float wordInk = word.SkipLast(1).Sum(t => t.w) + word[^1].ink;
            if (pieces[i].NewLine && (line.Count > 0 || lines.Count > 0)) End(true);
            else if (line.Count > 0 && x + wordInk > width) End(false);
            foreach (var (p, w, ink) in word)
            {
                line.Add(new(p.Text, p.Style, p.Face, x, w, p.Math));
                if (ink > 0) inked = x + ink;
                x += w;
                tallest = Math.Max(tallest, p.Style.Rise == 0 ? p.Style.Size : 0);
            }
            i = j;
        }
        if (line.Count > 0) End(true);
        if (tallest == 0) tallest = pieces.Select(p => p.Style.Size).DefaultIfEmpty(1).Max();

        bool rtl = PageText.IsRtl(string.Concat(pieces.Select(p => p.Text)));
        float lineHeight = tallest * factor * leading, slack = lineHeight - tallest * factor, top = 0;
        var rows = new List<Row>();
        foreach (var (items, w, last) in lines)
        {
            // A fraction is taller than its line.
            float up = 0, down = 0;
            foreach (var m in items.Select(i => i.Math).OfType<Formula>())
            {
                up = Math.Max(up, (m.Baseline - m.Box.Top - 0.95f * tallest) * factor - slack / 2);
                down = Math.Max(down, (m.Box.Bottom - m.Baseline - 0.3f * tallest) * factor - slack / 2);
            }
            var ordered = items.Any(i => i.Text.Any(PageText.IsRtl)) ? Reorder(items, rtl, factor) : items;
            rows.Add(new(ordered, w, top, up, up + lineHeight + down, last));
            top += up + lineHeight + down;
        }
        return new(rows, factor, lineHeight, top);
    }

    /// From reading order to left-to-right order on the page. A simple form of the Unicode bidirectional algorithm.
    static List<Item> Reorder(List<Item> line, bool rtl, float factor)
    {
        // Each letter with its direction. Signs and spaces follow their neighbours, or the paragraph when those differ.
        var letters = line.SelectMany((item, n) => item.Math != null ? [(Item: n, Text: "", Rtl: (bool?)false)]
            : item.Text.EnumerateRunes().Select(c => (Item: n, Text: c.ToString(), Rtl: c.ToString().Any(PageText.IsRtl) ? true : System.Text.Rune.IsLetterOrDigit(c) ? false : (bool?)null))).ToList();
        while (letters.Count > 0 && letters[^1].Text == " ") letters.RemoveAt(letters.Count - 1);
        var sides = new bool[letters.Count];
        for (int i = 0; i < letters.Count; i++)
        {
            if (letters[i].Rtl is { } known) { sides[i] = known; continue; }
            int next = letters.FindIndex(i, l => l.Rtl != null);
            bool? before = i > 0 ? sides[i - 1] : null, after = next < 0 ? null : letters[next].Rtl;
            sides[i] = before == after && before != null ? before.Value : rtl;
        }
        var parts = new List<(bool Rtl, List<Item> Items)>();
        for (int i = 0; i < letters.Count; i++)
        {
            var piece = line[letters[i].Item];
            if (parts.Count == 0 || parts[^1].Rtl != sides[i]) parts.Add((sides[i], []));
            var items = parts[^1].Items;
            // Letters join across pieces, so a passage in one style is shaped as a whole.
            if (items.Count > 0 && piece.Math is null && items[^1].Math is null && items[^1].Style == piece.Style && items[^1].Face.Handle == piece.Face.Handle)
                items[^1] = items[^1] with { Text = items[^1].Text + letters[i].Text };
            else items.Add(piece with { Text = letters[i].Text });
        }
        foreach (var part in parts.Where(p => p.Rtl)) part.Items.Reverse();
        if (rtl) parts.Reverse();
        var result = new List<Item>();
        float x = 0;
        foreach (var (side, items) in parts)
            foreach (var item in items)
            {
                string text = side && !item.Text.Any(PageText.IsRtl) ? string.Concat(item.Text.Reverse().Select(PageText.Mirror)) : item.Text;
                float w = item.Math != null ? item.Width : Measure(text, item.Style, item.Face, factor);
                result.Add(item with { Text = text, X = x, Width = w });
                x += w;
            }
        return result;
    }

    /// Tries the original width first, then the free space around it, then smaller type.
    public static (Laid Layout, SKRect Box, bool Fits) Fit(IReadOnlyList<Run> runs, SKRect original, SKRect available, string align, float leading, int originalLines, float largest = 1, float hang = 0)
    {
        var pieces = BreakSyllables(Split(runs));
        float size = runs.Max(r => r.Style.Size);
        SKRect Anchor(SKRect room) => align switch
        {
            "center" => Around(original.MidX, Math.Min(original.MidX - room.Left, room.Right - original.MidX), room),
            "right" => new(room.Left, room.Top, original.Right, room.Bottom),
            _ => new(original.Left, room.Top, room.Right, room.Bottom),
        };
        static SKRect Around(float mid, float half, SKRect r) => new(mid - half, r.Top, mid + half, r.Bottom);

        var tall = Anchor(new(original.Left - 1, available.Top, original.Right + 1, available.Bottom));
        var wide = Anchor(available);
        if (largest >= 1)
        {
            // A short label that wrapped only because its cell held two languages reads better on one line.
            var single = originalLines > 1 ? Wrap(pieces, wide.Width, 1, leading, hang) : null;
            if (single?.Lines.Count == 1 && Fits(single, wide)) return (single, wide, true);
            var first = Wrap(pieces, tall.Width, 1, leading, hang);
            if (first.Lines.Count <= originalLines && Fits(first, tall)) return (first, tall, true);
        }

        float min = Math.Clamp(5f / size, 0.5f, 0.8f); // about 5 pt; print that is already smaller may lose a fifth
        for (float f = Math.Max(min, largest); ; f = Math.Max(min, f - 0.03f))
        {
            var laid = Wrap(pieces, wide.Width, f, f < 0.9f ? Math.Min(leading, 1.12f) : leading, hang);
            if (Fits(laid, wide)) return (laid, wide, true);
            if (f <= min) return (laid, wide, false);
        }
        bool Fits(Laid l, SKRect b) => l.Height <= b.Height + 0.15f * size && l.Lines.All(r => r.Width <= b.Width + 0.5f);
    }

    /// Returns the area actually used.
    public static SKRect Draw(SKCanvas canvas, Laid laid, SKRect original, SKRect box, string align, bool middle, Raster.Underline? underline, Marks? marks = null, bool justify = false)
    {
        float top = middle ? Math.Clamp(original.MidY - laid.Height / 2, box.Top, Math.Max(box.Top, box.Bottom - laid.Height)) : original.Top;
        static float Tallest(Row row) => row.Items.Where(p => p.Style.Rise == 0).Select(p => p.Style.Size).DefaultIfEmpty(row.Items.Max(p => p.Style.Size)).Max();
        if (!middle)
        {
            // The first baseline goes where the original one was. A single reduced line keeps it too, so it stays level with its neighbours.
            float full = Tallest(laid.Lines[0]), set = full * laid.Factor;
            top -= (laid.LineHeight - set) / 2 + laid.Lines[0].Above;
            if (laid.Lines.Count == 1) top += 0.85f * (full - set);
        }
        var used = SKRect.Empty;
        foreach (var row in laid.Lines)
        {
            float x = align switch { "center" => box.MidX - row.Width / 2, "right" => box.Right - row.Width, _ => box.Left };
            float tallest = Tallest(row) * laid.Factor;
            float baseline = top + row.Top + row.Above + (laid.LineHeight - tallest) / 2 + 0.85f * tallest;
            // Both edges straight, as in the original: the rest of the line goes into its spaces.
            int gaps = row.Items.SkipLast(1).Count(p => p.Text.EndsWith(' '));
            float missing = justify && !row.Last && gaps > 0 && box.Width - row.Width is var m && m > 0 && m < 0.25f * box.Width && m / gaps < 1.2f * tallest ? m / gaps : 0, shift = 0;
            for (int i = 0; i < row.Items.Count; i++)
            {
                var (text, style, face, dx, width, math) = row.Items[i];
                float at = x + dx + shift, line = baseline - style.Rise * laid.Factor;
                float wide = missing > 0 && i < row.Items.Count - 1 && text.EndsWith(' ') ? missing : 0;
                shift += wide;
                using var paint = new SKPaint { Color = style.Color, IsAntialias = true };
                if (math is { Id: 0 }) continue; // only an indent
                if (math != null) marks?.Formulas.Add((math, at, baseline, laid.Factor));
                else
                {
                    using var font = new SKFont(face, style.Size * laid.Factor) { Subpixel = true, Embolden = style.Bold && !face.IsBold };
                    if (NeedsShaping(text)) canvas.DrawShapedText(Shaper(face), text, at, line, SKTextAlign.Left, font, paint);
                    else canvas.DrawText(text, at, line, SKTextAlign.Left, font, paint);
                }
                if (!style.Underlined && style.Link == 0) continue;
                bool runsOn = i + 1 < row.Items.Count && row.Items[i + 1].Style is var next && next.Underlined == style.Underlined && next.Link == style.Link;
                float end = at + (runsOn || math != null ? width + wide : Measure(text.TrimEnd(), style, face, laid.Factor));
                if (style.Underlined) canvas.DrawRect(at, baseline + 0.1f * tallest, end - at, 0.055f * tallest, paint);
                if (style.Link > 0) marks?.Links.Add((style.Link, new(at, baseline - 0.85f * tallest, end, baseline + 0.22f * tallest)));
            }
            if (underline != null)
            {
                using var paint = new SKPaint { Color = underline.Color };
                canvas.DrawRect(x, baseline + 0.1f * tallest, row.Width, underline.Thickness, paint);
            }
            var r = new SKRect(x, top + row.Top, x + (missing > 0 ? box.Width : row.Width), top + row.Top + row.Height);
            used = used.IsEmpty ? r : SKRect.Union(used, r);
        }
        return used;
    }
}
