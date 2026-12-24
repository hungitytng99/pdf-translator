using SkiaSharp;
using UglyToad.PdfPig;

namespace PdfTranslator;

/// <summary>What repeats through the file, seen from all pages, also those that are not translated.</summary>
sealed class DocumentFacts
{
    public required List<string> Texts;
    public required List<(string Text, SKRect Box)> Furniture; // headers and footers
    public required List<SKRect> Logos;
    public required Dictionary<int, string> Before, After;

    public static DocumentFacts Read(byte[] source)
    {
        using var pdf = PdfDocument.Open(source);
        var lines = new List<(string Text, SKRect Box)>();
        var pictures = new List<SKRect>();
        var bodies = new List<(int Page, float Width, List<Line> Lines)>();
        foreach (var page in pdf.GetPages())
        {
            var found = PageText.Lines(page.Letters, (float)page.Height, (_, _) => false);
            lines.AddRange(found.Select(l => (l.Text, l.Box)));
            bodies.Add((page.Number, (float)page.Width, found.Where(l => l.Angle == 0 && l.Text.Count(char.IsLetter) >= 25).ToList()));
            pictures.AddRange(page.GetImages().Select(i => i.BoundingBox).Where(b => b.Width * b.Height < 0.05 * page.Width * page.Height)
                .Select(b => new SKRect((float)b.Left, (float)(page.Height - b.Top), (float)b.Right, (float)(page.Height - b.Bottom))).Distinct());
        }
        static (int, int, int, int) Place(SKRect r) => ((int)MathF.Round(r.Left / 3), (int)MathF.Round(r.Top / 3), (int)MathF.Round(r.Right / 3), (int)MathF.Round(r.Bottom / 3));
        // A sentence that runs over the page break: each page then gets a glimpse of the other one.
        var repeated = lines.GroupBy(l => (l.Text, Place(l.Box))).Where(g => g.Count() >= 3).Select(g => g.Key.Text).ToHashSet();
        Dictionary<int, string> before = [], after = [];
        foreach (var (one, two) in bodies.Zip(bodies.Skip(1)))
        {
            List<Line> Column(List<Line> all, float width, bool right) =>
                all.Where(l => !repeated.Contains(l.Text)).ToList() is var body && body.Where(l => l.Box.Left > width / 2 == right).ToList() is { Count: >= 5 } half ? half : body;
            var end = Column(one.Lines, one.Width, true).OrderByDescending(l => l.Box.Bottom).Take(2).Reverse().ToList();
            var start = Column(two.Lines, two.Width, false).OrderBy(l => l.Box.Top).Take(2).ToList();
            foreach (var pair in new[] { end, start }) // a second line only when it belongs to the same paragraph
                if (pair.Count == 2 && pair[1].Box.Top - pair[0].Box.Bottom > 0.8f * pair[0].Box.Height) pair.RemoveAt(pair == end ? 0 : 1);
            if (end.Count == 0 || start.Count == 0 || ".!?:;。！？：；…".Contains(end[^1].Text.TrimEnd('"', '”', '»', ')', ' ').LastOrDefault('.')) || !(start[0].Text[0] is var c && char.IsLetter(c) && !char.IsUpper(c))) continue;
            before[two.Page] = "… " + string.Join(' ', end.Select(l => l.Text));
            after[one.Page] = string.Join(' ', start.Select(l => l.Text)) + " …";
        }
        return new DocumentFacts
        {
            Before = before,
            After = after,
            Texts = lines.Select(l => l.Text).ToList(),
            Furniture = lines.GroupBy(l => (l.Text, Place(l.Box))).Where(g => g.Count() >= 3).Select(g => g.First()).ToList(),
            Logos = pictures.GroupBy(Place).Where(g => g.Count() >= 3).Select(g => g.First()).ToList(),
        };
    }
}
