using System.Text;
using System.Text.RegularExpressions;
using SkiaSharp;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;

namespace PdfTranslator;

/// <param name="Rise">height above the baseline in points: superscripts and, negative, subscripts</param>
/// <param name="Link">number of the link that covers the text, 0 for none</param>
readonly record struct TextStyle(string Font, float Size, SKColor Color, bool Bold, bool Italic, bool Serif, float Rise = 0, int Link = 0, bool Underlined = false, bool Mono = false);
sealed record Run(string Text, TextStyle Style, Formula? Math = null);

/// A formula inside a line. It is moved as a picture of the original, never taken apart or translated.
sealed record Formula(int Id, string Text, SKRect Box, float Baseline, HashSet<int> Sequences);

/// One visual line. Box is in points from the page's top left, rotated by -Angle around the origin.
sealed class Line
{
    public required List<Run> Runs;
    public required SKRect Box;
    public required float Baseline;
    public required float Angle;
    public required HashSet<int> Sequences;
    public List<SKRect> Underlines = [];
    /// Where the words start behind a bullet or a number.
    public float? TextStart;
    public IEnumerable<Formula> Formulas => Runs.Select(r => r.Math).OfType<Formula>();
    public string Text => string.Concat(Runs.Select(r => r.Text));
    public TextStyle Dominant => (Runs.Any(r => r.Math is null) ? Runs.Where(r => r.Math is null) : Runs).GroupBy(r => r.Style).MaxBy(g => g.Sum(r => r.Text.Count(c => !char.IsWhiteSpace(c))))!.Key;
}

static class PageText
{
    /// A list mark with the space behind it: a sign, or a number like 1. a) (2).
    public static readonly Regex Bullet = new(@"^(?:[-–—*•●○■□◆◇▪▫·‣★☆※\uE000-\uF8FF]|[\u2700-\u27BF►▶]|\(?(?:\d{1,2}|\p{L})[.)](?=\s))\s*(?=\S)");

    readonly record struct Glyph(string Text, float X, float End, float Y, TextStyle Style, int Seq, Formula? Math = null, SKRect Ink = default);

    public static bool IsVisible(Letter l) => l.RenderingMode is not (TextRenderingMode.Neither or TextRenderingMode.NeitherClip);

    /// A picture from a symbol font without a character code. It means nothing as text, so it stays on the page as it is.
    static bool IsSymbol(Letter l) => l.Value.Length > 0 && l.Value.All(c => c is >= '\uE000' and <= '\uF8FF' or '\uFFFD' || c < ' ' && !char.IsWhiteSpace(c));

    /// Set in place of a letter whose character code the file does not explain. The model reads it from the picture.
    public const char Unknown = '\uFFFD';

    /// Text operators whose letters mostly have no character code: only their picture can be read.
    public static HashSet<int> Unreadable(IEnumerable<Letter> letters)
    {
        var all = letters.Where(l => IsVisible(l) && !string.IsNullOrWhiteSpace(l.Value)).ToList();
        // One operator can hold a single letter, so the whole font on the page is judged. Symbol fonts are meant to be pictures.
        return all.GroupBy(l => l.FontName).Where(g => g.Count() >= 12 && g.Count(IsSymbol) > 0.4 * g.Count()
                && !Regex.IsMatch(g.Key ?? "", "symbol|dingbat|icon|awesome|emoji|wingding|webding|marlett", RegexOptions.IgnoreCase))
            .SelectMany(g => g).Select(l => l.TextSequence).ToHashSet();
    }

    /// Horizontal advance of each text operator in 1/1000 em, for ContentStripper.
    public static Dictionary<int, double> Advances(IEnumerable<Letter> letters) => letters
        .GroupBy(l => l.TextSequence)
        .ToDictionary(g => g.Key, g =>
        {
            PdfPoint a = g.First().StartBaseLine, b = g.Last().EndBaseLine;
            double size = g.First().PointSize;
            return size > 0 ? Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2)) / size * 1000 : 0;
        });

    /// <param name="hasRule">true when the page without text shows a table border in this rectangle; the flag asks for a vertical one</param>
    /// <param name="underlines">the underlined stretches of a line, given its box and baseline</param>
    /// <param name="links">where the page's links are</param>
    /// <param name="border">true when a thin vertical line crosses this rectangle. Without it the lines are only read, not set again, and cells that touch stay together</param>
    public static List<Line> Lines(IEnumerable<Letter> letters, float pageHeight, Func<SKRect, bool, bool> hasRule,
        Func<SKRect, float, IEnumerable<SKRect>>? underlines = null, IReadOnlyList<(SKRect Box, int Id)>? links = null, Func<SKRect, bool>? border = null)
    {
        var lines = new List<Line>();
        int formulas = 0;
        foreach (var direction in letters.Where(IsVisible).GroupBy(Angle))
        {
            var toLocal = SKMatrix.CreateRotationDegrees(-direction.Key);
            var toPage = SKMatrix.CreateRotationDegrees(direction.Key);
            var glyphs = direction.Select(l =>
            {
                var a = toLocal.MapPoint((float)l.StartBaseLine.X, pageHeight - (float)l.StartBaseLine.Y);
                var b = toLocal.MapPoint((float)l.EndBaseLine.X, pageHeight - (float)l.EndBaseLine.Y);
                var style = Style(l);
                if (links != null && direction.Key == 0)
                    for (int i = 0; i < links.Count && style.Link == 0; i++)
                        if (links[i].Box.Contains((a.X + b.X) / 2, a.Y - 0.3f * style.Size)) style = style with { Link = links[i].Id };
                return new Glyph(IsSymbol(l) ? Unknown.ToString() : l.Value, Math.Min(a.X, b.X), Math.Max(a.X, b.X), a.Y, style, l.TextSequence,
                    Ink: new((float)l.BoundingBox.Left, pageHeight - (float)l.BoundingBox.Top, (float)l.BoundingBox.Right, pageHeight - (float)l.BoundingBox.Bottom));
            }).ToList();
            DropSymbols(glyphs);
            if (direction.Key == 0) GroupFormulas(glyphs, ref formulas);

            // Rows share a baseline. Rows are then cut wherever there is a wide gap or a table border.
            var rows = new List<List<Glyph>>();
            foreach (var g in glyphs.OrderBy(g => g.Y))
            {
                var row = rows.Count > 0 ? rows[^1] : null;
                if (row != null && Math.Abs(row[^1].Y - g.Y) < 0.2f * Math.Min(row[^1].Style.Size, g.Style.Size)) row.Add(g);
                else rows.Add([g]);
            }
            // Letters borrowed from another font can sit a little lower. So do subscripts. They belong to the line above when they fill gaps in it.
            for (int i = rows.Count - 1; i > 0; i--)
            {
                List<Glyph> above = rows[i - 1], row = rows[i];
                if (row[0].Y - above[^1].Y < 0.35f * Math.Max(above[^1].Style.Size, row[0].Style.Size)
                    && !row.Any(g => above.Any(a => Math.Min(a.End, g.End) - Math.Max(a.X, g.X) > 0.15f * g.Style.Size)))
                { above.AddRange(row); rows.RemoveAt(i); }
            }
            // The same for a few letters only: an accented letter from another font than the rest of its word, in a row that also holds other cells.
            for (int i = 1; i < rows.Count; i++)
            {
                var (few, many) = rows[i].Count < rows[i - 1].Count ? (rows[i], rows[i - 1]) : (rows[i - 1], rows[i]);
                float larger = Math.Max(rows[i][0].Style.Size, rows[i - 1][^1].Style.Size);
                bool script = few[0].Style.Size < 0.92f * many[0].Style.Size; // footnote marks, exponents, indices
                if (rows[i][0].Y - rows[i - 1][^1].Y >= (script ? 0.6f : 0.35f) * larger) continue;
                var chunks = new List<List<Glyph>>();
                foreach (var g in few.Where(g => !string.IsNullOrWhiteSpace(g.Text)).OrderBy(g => g.X))
                    if (chunks.Count > 0 && g.X - chunks[^1][^1].End < 0.3f * g.Style.Size) chunks[^1].Add(g);
                    else chunks.Add([g]);
                foreach (var chunk in chunks.Where(c => c.Count <= 4))
                {
                    float size = chunk[0].Style.Size, left = chunk[0].X, right = chunk[^1].End;
                    var solid = many.Where(m => !string.IsNullOrWhiteSpace(m.Text)).ToList();
                    if (rows[i][0].Y - rows[i - 1][^1].Y >= 0.35f * larger && chunk.Any(c => c.Text[0] >= 0x2E80 && !char.IsSurrogate(c.Text[0]))) continue; // two lines of tiny Japanese
                    if (solid.Any(m => Math.Min(m.End, right) - Math.Max(m.X, left) > 0.15f * size)) continue;
                    if (!solid.Any(m => Math.Abs(left - m.End) < 0.3f * size || Math.Abs(m.X - right) < 0.3f * size)) continue;
                    many.AddRange(chunk);
                    few.RemoveAll(chunk.Contains);
                }
            }
            rows.RemoveAll(r => r.Count == 0);

            // The gap between two columns can be hardly wider than a space. Other rows nearby then have a piece at the same place, and nothing crosses the gap.
            var pieces = new List<(float X, float End, float Y)>();
            foreach (var row in rows)
            {
                float? from = null, end = null;
                foreach (var g in row.Where(g => !string.IsNullOrWhiteSpace(g.Text)).OrderBy(g => g.X))
                {
                    if (from != null && g.X - end > 0.5f * g.Style.Size) { pieces.Add((from.Value, end!.Value, row[0].Y)); from = null; }
                    from ??= g.X; end = Math.Max(end ?? 0, g.End);
                }
                if (from != null) pieces.Add((from.Value, end!.Value, row[0].Y));
            }
            bool Gutter(float y, Glyph before, Glyph after)
            {
                if (char.IsDigit(before.Text[^1]) && (char.IsDigit(after.Text[0]) || after.Text[0] is '+' or '-' or '−')) return true; // cells with numbers
                float em = after.Style.Size, near = Math.Max(0.6f, 0.08f * em), middle = (before.End + after.X) / 2;
                var around = pieces.Where(p => Math.Abs(p.Y - y) is var d && d > 0.5f * em && d < 9 * em).ToList();
                int same = pieces.Where(p => p.Y == y && p.X == after.X).Select(p => around.Count(o =>
                    Math.Abs(o.X - p.X) < near || Math.Abs(o.End - p.End) < near || Math.Abs(o.X + o.End - p.X - p.End) < 2 * near)).FirstOrDefault();
                int across = around.Count(p => p.X < middle && p.End > middle);
                return same >= 3 && (after.X - before.End > 0.7f * em ? 2 * across <= same : across == 0);
            }
            foreach (var row in rows)
            {
                var part = new List<Glyph>();
                foreach (var g in row.OrderBy(g => g.X))
                {
                    if (part.Count > 0)
                    {
                        // Slides often use a row of spaces to jump over a check box or to the next column.
                        var prev = part.Where(o => !string.IsNullOrWhiteSpace(o.Text)).DefaultIfEmpty().MaxBy(o => o.End);
                        float em = Math.Max(prev.Style.Size, g.Style.Size), gap = g.X - prev.End;
                        if (prev.Text != null && !string.IsNullOrWhiteSpace(g.Text) && (gap > 1.3f * em || gap > 0.5f * em && !Regex.IsMatch(string.Concat(part.Select(o => o.Text)).Trim(), @"^([^\p{L}\p{N}]{1,2}|\(?[\p{L}\p{N}]{1,3}[.)])$") && Gutter(row[0].Y, prev, g) || (gap > 0.3f * em && direction.Key % 90 == 0
                            && hasRule(toPage.MapRect(new SKRect(prev.End, g.Y - 0.6f * em, g.X, g.Y)), direction.Key % 180 == 0))))
                        { Add(part); part = []; }
                        else if (prev.Text != null && !string.IsNullOrWhiteSpace(g.Text) && direction.Key == 0 && border != null)
                        {
                            float large = em, small = Math.Min(prev.Style.Size, g.Style.Size), slack = 0.15f * em;
                            // A heading beside small print: what is a space for the heading is a column gap for the small letters.
                            bool beside = small >= 6 && large > 1.3f * small && (gap > 0.8f * small && gap > 0.45f * large
                                // Not even on one baseline: two text boxes. (An index comes after its letter without a gap.)
                                || prev.Style.Size > g.Style.Size && g.Seq != prev.Seq && gap > 0.5f * small && Math.Abs(g.Y - prev.Y) > 0.05f * large);
                            // Two cells that fill their width touch each other. The border between them tells them apart, and each cell has its own operator.
                            bool cells = g.Seq != prev.Seq && gap <= 0.3f * em && gap > -0.2f * em
                                && border(new SKRect(Math.Min(prev.End, g.X) - slack, g.Y - 0.85f * em, Math.Max(prev.End, g.X) + slack, g.Y + 0.2f * em));
                            if (beside || cells) { Add(part); part = []; }
                        }
                    }
                    part.Add(g);
                }
                Add(part);
            }

            void Add(List<Glyph> part)
            {
                while (part.Count > 0 && string.IsNullOrWhiteSpace(part[^1].Text)) part.RemoveAt(part.Count - 1);
                var visible = part.Where(g => !string.IsNullOrWhiteSpace(g.Text)).ToList();
                if (visible.Count == 0) return;
                float size = visible.Max(g => g.Style.Size), common = visible.GroupBy(g => g.Style.Size).MaxBy(g => g.Count())!.Key;
                var levels = visible.Where(g => g.Style.Size > 0.92f * common).Select(g => g.Y).Order().ToList();
                float y = levels[(levels.Count - 1) / 2];
                var box = new SKRect(visible.Min(g => g.X), y - 0.85f * size, visible.Max(g => g.End), y + 0.22f * size);
                var marked = direction.Key == 0 && underlines != null
                    // A rule with little text above it is a line to write on.
                    ? underlines(box, y).Where(m => visible.Sum(g => Math.Max(0, Math.Min(g.End, m.Right) - Math.Max(g.X, m.Left))) > 0.65f * m.Width).ToList() : [];

                var clean = new List<Glyph>(); // with a glyph for every space
                Glyph? last = null;
                foreach (var given in part.SkipWhile(g => string.IsNullOrWhiteSpace(g.Text)))
                {
                    var g = given;
                    // Fake bold draws the same glyph twice.
                    if (last is { } d && d.Text == g.Text && Math.Abs(d.X - g.X) < 0.12f * g.Style.Size && g.Text != " ") continue;
                    bool space = string.IsNullOrWhiteSpace(g.Text);
                    var style = g.Style;
                    if (style.Size < 0.92f * common && Math.Abs(y - g.Y) > 0.1f * common) style = style with { Rise = MathF.Round((y - g.Y) * 2) / 2 };
                    if (!space && last is { } p && p.Text != " " && g.X - p.End > 0.18f * g.Style.Size) clean.Add(new(" ", p.End, g.X, y, style, g.Seq));
                    g = g with { Text = space ? " " : g.Text, Style = style };
                    clean.Add(g); last = g;
                }

                foreach (var m in marked.ToList())
                {
                    var under = Enumerable.Range(0, clean.Count).Where(i => m.Left - 0.5f < (clean[i].X + clean[i].End) / 2 && (clean[i].X + clean[i].End) / 2 < m.Right + 0.5f).ToList();
                    // An underline starts and ends with a word. Other lines there belong to a drawing.
                    bool Inside(int i) => i > 0 && i < clean.Count && char.IsLetterOrDigit(clean[i - 1].Text[^1]) && char.IsLetterOrDigit(clean[i].Text[0]);
                    if (under.Count == 0 || Inside(under[0]) || Inside(under[^1] + 1)) { marked.Remove(m); continue; }
                    foreach (int i in under) clean[i] = clean[i] with { Style = clean[i].Style with { Underlined = true } };
                }

                int words = PageText.Bullet.Match(string.Concat(clean.Select(g => g.Text))).Length, first = 0;
                for (int n = 0; n < words && first < clean.Count; first++) n += clean[first].Text.Length;

                var runs = new List<Run>();
                foreach (var g in Logical(clean))
                {
                    if (g.Math != null) runs.Add(new Run(g.Text, g.Style, g.Math));
                    else if (runs.Count > 0 && runs[^1].Math is null && (g.Text == " " || runs[^1].Style == g.Style)) runs[^1] = runs[^1] with { Text = runs[^1].Text + g.Text };
                    else runs.Add(new Run(g.Text, g.Style));
                }
                // A glyph missing from the font is often borrowed from another one mid-word: that is not a style change.
                var merged = new List<Run>();
                foreach (var run in runs)
                {
                    if (run.Math != null) { merged.Add(run); continue; }
                    var main = runs.Where(r => r.Math is null && r.Style with { Font = "", Serif = false } == run.Style with { Font = "", Serif = false })
                        .GroupBy(r => r.Style).MaxBy(q => q.Sum(r => r.Text.Length))!.Key;
                    if (merged.Count > 0 && merged[^1].Math is null && merged[^1].Style == main) merged[^1] = merged[^1] with { Text = merged[^1].Text + run.Text };
                    else merged.Add(run with { Style = main });
                }
                // The space after a passage in another style belongs to the line, not to the passage.
                var usual = merged.Where(m => m.Math is null).GroupBy(m => m.Style).MaxBy(m => m.Sum(o => o.Text.Length))?.Key;
                for (int i = 0; i + 1 < merged.Count; i++)
                    if (merged[i].Math is null && merged[i + 1].Math is null && merged[i].Style != usual && merged[i].Text.EndsWith(' ') && merged[i].Text.Length > 1)
                    {
                        merged[i + 1] = merged[i + 1] with { Text = " " + merged[i + 1].Text };
                        merged[i] = merged[i] with { Text = merged[i].Text[..^1] };
                    }
                runs = merged;
                lines.Add(new Line
                {
                    Runs = runs,
                    Baseline = y,
                    Angle = direction.Key,
                    Box = box,
                    Underlines = marked,
                    TextStart = first > 0 && first < clean.Count ? clean[first].X : null,
                    Sequences = part.Select(g => g.Seq).Concat(part.Where(g => g.Math != null).SelectMany(g => g.Math!.Sequences)).ToHashSet(),
                });
            }
        }
        return lines.OrderBy(l => l.Angle != 0).ThenBy(l => MathF.Round(l.Box.Top / 4)).ThenBy(l => l.Box.Left).ToList();
    }

    /// Bullets and icons stay on the page. A letter without a code in the middle of a word is a letter.
    static void DropSymbols(List<Glyph> glyphs)
    {
        if (glyphs.All(g => g.Text[..Math.Min(1, g.Text.Length)] != "\uFFFD")) return;
        var solid = glyphs.Where(g => g.Text.Any(char.IsLetter)).ToList();
        glyphs.RemoveAll(g => g.Text == "\uFFFD" && !solid.Any(o => Math.Abs(o.Y - g.Y) < 0.1f * g.Style.Size && Math.Abs(o.Style.Size - g.Style.Size) < 0.1f * g.Style.Size
            && o.Style.Font == g.Style.Font && (Math.Abs(o.X - g.End) < 0.12f * g.Style.Size || Math.Abs(g.X - o.End) < 0.12f * g.Style.Size)));
    }

    static bool IsMath(Glyph g) => g.Text.EnumerateRunes().Any(r => r.Value is >= 0x1D400 and <= 0x1D7FF)
        || Regex.IsMatch(g.Style.Font, @"^(CMMI|CMSY|CMEX|CMBSY|MSAM|MSBM|MTMI|MTSY|MTEX|TXMI|TXSY|TXEX|PXMI|PXSY|RMTMI|EUEX|EUFM|LASY|BBOLD|DSROM|WASY|STMARY)|Math|MT ?Extra", RegexOptions.IgnoreCase) && !string.IsNullOrWhiteSpace(g.Text);

    /// Finds formulas by their fonts and letters, with everything set around them: indices, fractions, brackets, digits.
    static void GroupFormulas(List<Glyph> glyphs, ref int count)
    {
        var seeds = glyphs.Where(IsMath).ToHashSet();
        if (seeds.Count == 0) return;
        bool Joins(Glyph g) => seeds.Contains(g) || !string.IsNullOrWhiteSpace(g.Text) && !g.Text.Any(char.IsLetter) && g.Math is null && g.Text is not ("." or "," or ";" or ":" or "\uFFFD" or "•");
        // Letters next to a formula belong to it when they are variables or indices: a single italic letter, or small ones.
        var words = glyphs.Where(g => g.Text.Any(char.IsLetter)).ToLookup(g => MathF.Round(g.Y));
        bool Variable(Glyph g) => g.Style.Italic && g.Text.All(char.IsLetter) && !words[MathF.Round(g.Y)].Any(o => o != g && (Math.Abs(o.X - g.End) < 0.12f * g.Style.Size || Math.Abs(g.X - o.End) < 0.12f * g.Style.Size));
        var near = seeds.ToLookup(g => MathF.Round(g.Y / 20));
        bool Close(Glyph g) => Enumerable.Range(-1, 3).Any(k => near[MathF.Round(g.Y / 20) + k].Any(s => Math.Abs(s.Y - g.Y) < 0.8f * s.Style.Size && Math.Abs(s.X - g.X) < 12 * s.Style.Size));
        bool Index(Glyph g) => glyphs.Any(o => o.Style.Size * 0.8f > g.Style.Size && Math.Abs(o.Y - g.Y) is var d && d > 0.08f * o.Style.Size && d < 0.6f * o.Style.Size && Math.Abs(o.End - g.X) < 4 * o.Style.Size);
        var free = glyphs.Where(g => seeds.Contains(g) || Joins(g) || g.Math is null && g.Text.Any(char.IsLetter) && (g.Style.Italic || g.Style.Size < 0.8f * seeds.Max(s => s.Style.Size)) && Close(g) && (Variable(g) || Index(g))).OrderBy(g => g.X).ToList();
        foreach (var seed in seeds.OrderByDescending(g => g.Style.Size).ThenBy(g => g.X).ToList())
        {
            if (!free.Remove(seed)) continue;
            var group = new List<Glyph> { seed };
            float em = seed.Style.Size, left = seed.X, right = seed.End;
            for (bool more = true; more;)
            {
                more = false;
                foreach (var g in free.Where(g => g.X < right + 0.42f * em && g.End > left - 0.42f * em && Math.Abs(g.Y - seed.Y) < 0.8f * em).ToList())
                {
                    group.Add(g); free.Remove(g); more = true;
                    left = Math.Min(left, g.X); right = Math.Max(right, g.End);
                }
            }
            // Decimal points and commas between its parts.
            foreach (var g in glyphs.Where(g => !group.Contains(g) && g.Math is null && g.X >= left - 0.02f * em && g.End <= right + 0.02f * em && Math.Abs(g.Y - seed.Y) < 0.5f * em && !g.Text.Any(char.IsLetter)).ToList())
            {
                group.Add(g); free.Remove(g);
            }
            // A single symbol like the variable x is ordinary text in another font.
            if (group.Count(g => !string.IsNullOrWhiteSpace(g.Text)) < 2)
            {
                string letter = seed.Text.Normalize(NormalizationForm.FormKC);
                if (letter.All(char.IsLetter)) glyphs[glyphs.IndexOf(seed)] = seed with { Text = letter, Style = seed.Style with { Italic = true, Serif = true } };
                continue;
            }
            var main = group.Where(g => g.Style.Size > 0.85f * em).Select(g => g.Y).Order().ToList();
            float y = main[(main.Count - 1) / 2];
            var box = new SKRect(left, group.Min(g => g.Y - 0.95f * g.Style.Size), right, group.Max(g => g.Y + 0.32f * g.Style.Size));
            // Large brackets and integral signs reach far from their baseline.
            foreach (var ink in group.Select(g => g.Ink).Where(k => k.Width > 0 && k.Height > 0 && k.Top > box.Top - 3 * em && k.Bottom < box.Bottom + 3 * em && k.Left > left - em && k.Right < right + em)) box = SKRect.Union(box, ink);
            glyphs.RemoveAll(group.Contains);
            string text = string.Concat(group.OrderBy(g => g.X).ThenBy(g => g.Y).Select(g => g.Text)).Normalize(NormalizationForm.FormKC);
            var formula = new Formula(++count, text, box, y, group.Select(g => g.Seq).ToHashSet());
            glyphs.Add(new Glyph(text, left, right, y, seed.Style, seed.Seq, formula));
        }
    }

    public static bool IsRtl(char c) => c is >= '\u0590' and <= '\u08FF' or >= '\uFB1D' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFC';
    public static bool IsRtl(string s) => s.Count(IsRtl) is var n && n > 0 && n >= s.Count(char.IsLetter) - n;

    /// Brackets point the other way in right-to-left text.
    public static char Mirror(char c) => "()[]{}<>«»".IndexOf(c) is var i and >= 0 ? "()[]{}<>«»"[i ^ 1] : c;

    /// From left-to-right order on the page to reading order.
    static List<Glyph> Logical(List<Glyph> visual)
    {
        if (!visual.Any(g => g.Text.Any(IsRtl))) return visual;
        bool rtl = IsRtl(string.Concat(visual.Select(g => g.Text)));
        // Latin words and numbers run left to right in either case, with the signs and spaces between them.
        bool? Side(Glyph g) => g.Text.Any(IsRtl) ? true : g.Text.Any(char.IsLetterOrDigit) || g.Math != null ? false : null;
        var parts = new List<(bool Rtl, List<Glyph> Glyphs)>();
        for (int i = 0; i < visual.Count; i++)
        {
            bool side = Side(visual[i]) ?? rtl;
            if (Side(visual[i]) is null)
            {
                bool? before = visual.Take(i).Select(Side).LastOrDefault(x => x != null), after = visual.Skip(i + 1).Select(Side).FirstOrDefault(x => x != null);
                if (before == after && before != null) side = before.Value;
            }
            if (parts.Count == 0 || parts[^1].Rtl != side) parts.Add((side, []));
            parts[^1].Glyphs.Add(visual[i]);
        }
        foreach (var (_, glyphs) in parts.Where(p => p.Rtl))
        {
            glyphs.Reverse();
            // The file has the bracket as it looks. In reading order an opening one comes first, whichever way it points.
            for (int i = 0; i < glyphs.Count; i++) glyphs[i] = glyphs[i] with { Text = string.Concat(glyphs[i].Text.Select(Mirror)) };
        }
        if (rtl) parts.Reverse();
        // "25.4 ± 0.05 mm" is shown as "mm 0.05 ± 25.4" there: numbers with units follow the direction of the line.
        if (rtl)
            foreach (var p in parts.Where(p => !p.Rtl && Regex.IsMatch(string.Concat(p.Glyphs.Select(g => g.Text)).Trim(), @"^(\p{Ll}{1,3} |[^\p{L}\s]+ )+[^\p{L}\s]*\d[^\p{L}\s]*$")))
            {
                var words = new List<List<Glyph>> { new() };
                foreach (var g in p.Glyphs)
                    if (g.Text == " ") { words.Add([g]); words.Add([]); }
                    else words[^1].Add(g);
                words.Reverse();
                p.Glyphs.Clear(); p.Glyphs.AddRange(words.SelectMany(w => w));
            }
        return parts.SelectMany(p => p.Glyphs).Select(g => g.Text.Any(c => c >= '\uFB1D' && IsRtl(c)) ? g with { Text = g.Text.Normalize(NormalizationForm.FormKC) } : g).ToList();
    }

    static float Angle(Letter l)
    {
        double dx = l.EndBaseLine.X - l.StartBaseLine.X, dy = l.EndBaseLine.Y - l.StartBaseLine.Y;
        return Math.Abs(dx) + Math.Abs(dy) < 1e-3 ? 0 : MathF.Round((float)(-Math.Atan2(dy, dx) * 180 / Math.PI)) + 0f;
    }

    static TextStyle Style(Letter l)
    {
        string name = l.FontName ?? "";
        if (name.IndexOf('+') == 6) name = name[7..];
        bool Has(params string[] parts) => parts.Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase));
        var color = SKColors.Black;
        try
        {
            if (l.Color?.ToRGBValues() is { } c) color = new SKColor(To8(c.r), To8(c.g), To8(c.b));
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException) { /* pattern colour: use black */ }
        return new TextStyle(
            Regex.Replace(Regex.Replace(name, @"[,-](Bold|Italic|Oblique|Regular|Medium|Light|Semi|Black|Heavy).*$", "", RegexOptions.IgnoreCase), "(PS)?(MT)?$", "").Trim(),
            Math.Max(1, MathF.Round((float)l.PointSize * 2) / 2), color,
            // LaTeX names its fonts in its own way: CMBX is bold, "NimbusRomNo9L-Medi" too.
            Has("bold", "black", "heavy", "demi") || Regex.IsMatch(name, @"Medi(?!um)|^(CMBX|SFBX|CMSSBX|CMMIB|CMBSY|LMB)|-Bd"),
            Has("italic", "oblique", "ital", "slanted") || Regex.IsMatch(name, @"^(CMTI|CMMI|SFTI|CMSL|SFSL|CMBXTI)|Obli|-It$|-BdIt$"),
            Has("times", "roman", "serif", "mincho", "georgia", "garamond", "cambria", "song", "libertin", "palatino", "palladio", "pagella", "termes", "pazo", "utopia", "antiqua", "cmsl", "sfti", "bookman", "century", "stix", "cmr", "cmmi", "cmti", "cmbx", "sfrm", "lmroman", "nimbusrom", "minion", "charter") && !Has("sans"),
            Mono: Has("mono", "courier", "consol", "typewriter", "menlo", "sourcecode") || Regex.IsMatch(name, "^(CMTT|SFTT|LMMono)"));
        static byte To8(double v) => (byte)Math.Clamp(Math.Round(v * 255), 0, 255);
    }
}
