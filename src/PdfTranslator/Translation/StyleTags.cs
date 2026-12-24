using System.Text;
using System.Text.RegularExpressions;

namespace PdfTranslator;

/// <summary>The text format between the tool and the model: numbered lines out, and &lt;s2&gt;tags&lt;/s2&gt; for passages in another style both ways.</summary>
static class StyleTags
{
    /// One row per line: 12 [47,380,92,392] s3 text. Only passages that look different from the rest of their line are tagged.
    public static string[] Describe(PageWork p)
    {
        int StyleId(TextStyle s)
        {
            if (!p.Styles.Contains(s)) p.Styles.Add(s);
            return p.Styles.IndexOf(s);
        }
        return p.Lines.Select((l, i) =>
        {
            var main = l.Dominant;
            var text = new StringBuilder();
            foreach (var r in l.Runs)
                if (r.Math != null) text.Append($"<f{r.Math.Id}>{r.Text}</f{r.Math.Id}>");
                else text.Append(string.IsNullOrWhiteSpace(r.Text) || LooksLike(r.Style, main) ? r.Text : $"<s{StyleId(r.Style)}>{r.Text}</s{StyleId(r.Style)}>");
            return $"{i} [{(int)l.Box.Left},{(int)l.Box.Top},{(int)l.Box.Right},{(int)l.Box.Bottom}]{(l.Angle == 0 ? "" : $" turned {l.Angle}")} s{StyleId(main)} {text.Replace('\n', ' ').Replace('\r', ' ')}";
        }).ToArray();
    }

    public static List<Run> Parse(string text, List<TextStyle> styles, TextStyle fallback, Dictionary<int, Formula> formulas)
    {
        var runs = new List<Run>();
        var style = fallback;
        // <f3/>, or with the words of the formula inside, as in the question. Each formula is set once.
        foreach (string part in Regex.Split(text, @"(</?s\d+>|<f\d+\s*/>|<f\d+>.*?</f\d+>)", RegexOptions.Singleline))
        {
            if (Regex.Match(part, @"^<f(\d+)") is { Success: true } f)
            {
                if (formulas.TryGetValue(int.Parse(f.Groups[1].Value), out var formula) && runs.All(r => r.Math != formula)) runs.Add(new(formula.Text, style with { Link = 0, Underlined = false }, formula));
                continue;
            }
            if (Regex.Match(part, @"^<(/?)s(\d+)>$") is { Success: true } m)
                style = m.Groups[1].Length == 0 && int.Parse(m.Groups[2].Value) is var id && id < styles.Count ? styles[id] : fallback;
            else if (part.Length > 0) runs.Add(new(part, style));
        }
        return runs;
    }

    /// Accented letters often come from a second font. That is no change of style.
    public static bool LooksLike(TextStyle a, TextStyle b) => a.Color == b.Color && a.Bold == b.Bold && a.Italic == b.Italic && Math.Abs(a.Size - b.Size) < 0.06f * b.Size
        && a.Underlined == b.Underlined && a.Link == b.Link && Math.Sign(a.Rise) == Math.Sign(b.Rise);
}
