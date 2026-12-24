using System.Text.RegularExpressions;
using SkiaSharp;
using Xunit;

namespace PdfTranslator.Tests;

/// Pages with so much on them that they are asked for in parts.
public sealed class DensePageTests : DocumentTest
{
    /// Three blocks of 61 lines. The third one repeats the first. Without rules the columns have to be close: far apart they are separate drawings.
    static string Dense(string folder, bool ruled)
    {
        var pdf = new RawPdf();
        var page = new System.Text.StringBuilder();
        double y = 40;
        for (int block = 0; block < 3; block++)
        {
            string name = block == 1 ? "B" : "A";
            page.Append(RawPdf.Text($"Wrapped title {name}", 60, y, 9)).Append(RawPdf.Text("on two lines", 60, y + 10, 9));
            y += 26;
            for (int row = 0; row < 20; row++, y += 11)
                for (int column = 0; column < 3; column++)
                    page.Append(row == 19 && column == 2 ? "" : RawPdf.Text($"Item {name}{row * 3 + column}", 60 + (ruled ? 170 : 55) * column, y, 9));
            if (ruled) page.Append(RawPdf.Rule(40, y - 7, 555, y - 7));
            y += ruled ? 4 : 32;
        }
        pdf.Page(page.ToString());
        return pdf.Save(folder);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Divides_a_dense_page_and_translates_a_repeated_form_once(bool ruled)
    {
        _models.Reply = r =>
        {
            if (r.Kind != "text") return null;
            var lines = FakeModels.Lines(r.Prompt);
            var blocks = new List<object>();
            for (int i = 0; i < lines.Count; i++)
                if (lines[i].Text.StartsWith("Wrapped")) { blocks.Add(new { l = new[] { lines[i].Id, lines[i + 1].Id }, a = "l", t = $"Titre {lines[i].Text[^1]} sur deux lignes" }); i++; }
                else blocks.Add(new { l = new[] { lines[i].Id }, a = "l", t = lines[i].Text.Replace("Item", "Objet") });
            return new { keep = Array.Empty<int>(), blocks };
        };
        string input = Dense(_folder, ruled);
        await Translate(input);

        var asked = _models.Requests.Where(r => r.Kind == "text").Select(r => FakeModels.Lines(r.Prompt)).ToList();
        Assert.All(asked, lines => Assert.True(lines.Count <= 130));
        Assert.Equal(2 * 61, asked.Sum(lines => lines.Count)); // not 3
        string text = Pages(Out)[0];
        Assert.DoesNotContain("Item", text);
        Assert.Equal(3 * 59, Regex.Count(text, "Objet"));
        Assert.Equal(2, Regex.Count(text, "Titre A sur deux lignes"));
        // The answer for the first form is set into the third one, each cell in its own place.
        var (before, after) = (Words(input).Where(w => w.Text is "A0" or "A31" or "A58").ToList(), Words(Out).Where(w => w.Text is "A0" or "A31" or "A58").ToList());
        Assert.Equal(6, after.Count);
        foreach (var word in before)
            Assert.Contains(after, w => w.Text == word.Text && Math.Abs(w.BoundingBox.Bottom - word.BoundingBox.Bottom) < 2 && Math.Abs(w.BoundingBox.Left - word.BoundingBox.Left) < 12);
    }

    /// The boxes of a reply count from the top of its strip.
    [Fact]
    public async Task Divides_a_scan_with_much_text_and_puts_the_parts_together()
    {
        string input = Samples.Scan(_folder);
        var strips = new List<int>();
        _models.Reply = r =>
        {
            if (r.Kind != "image") return null;
            Assert.Contains("a strip of a page", r.Prompt);
            string data = Regex.Match(r.Body.GetRawText(), "\"data\":\\s*\"([^\"]+)\"").Groups[1].Value;
            using var picture = SKBitmap.Decode(Convert.FromBase64String(Regex.Unescape(data)));
            lock (strips) strips.Add(picture.Height);
            var red = Samples.Ink(picture, c => c.Red > 150 && c.Green < 90);
            object[] items = red.IsEmpty ? [] : [new { b = new[] { new[] { red.Left, red.Top, red.Right, red.Bottom } }, s = "WARNING", t = "ATTENTION", a = "l", w = true }];
            return new { items };
        };
        await Translate(input);
        Assert.True(strips.Count > 1);
        var words = Words(Out).Where(w => w.Text == "ATTENTION").ToList();
        Assert.Equal(2, words.Count); // one near the top, one near the bottom
        Assert.InRange(words.Max(w => w.BoundingBox.Bottom) / 842, 0.90, 0.97);
        Assert.InRange(words.Min(w => w.BoundingBox.Bottom) / 842, 0.02, 0.09);
    }
}
