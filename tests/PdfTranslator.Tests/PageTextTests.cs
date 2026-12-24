using System.Text.RegularExpressions;
using SkiaSharp;
using UglyToad.PdfPig.Content;
using Xunit;

namespace PdfTranslator.Tests;

/// How text can be drawn on a page, and how the new text has to look then.
public sealed class PageTextTests : DocumentTest
{
    /// Answers with one block for the whole page.
    void Answer(string text, string align = "l", Func<FakeModels.Line, bool>? keep = null) => _models.Reply = r =>
    {
        if (r.Kind != "text") return null;
        var lines = FakeModels.Lines(r.Prompt).ToLookup(l => keep?.Invoke(l) == true);
        return new { keep = lines[true].Select(l => l.Id), blocks = new[] { new { l = lines[false].Select(l => l.Id), a = align, t = text } } };
    };

    string Prompt => _models.Requests.First(r => r.Kind == "text").Prompt;

    /// The four operators that show text, one after the other, in a page that relies on where each of them leaves the cursor.
    [Fact]
    public async Task Takes_out_every_kind_of_text_command_and_moves_nothing_else()
    {
        var pdf = new RawPdf();
        pdf.Page("""
            q 10 0 0 10 500 700 cm BI /W 2 /H 2 /CS /G /BPC 8 ID abEI EI Q % a comment (with a bracket
            BT /F1 12 Tf 14 TL 60 700 Td (Pump) Tj [-4000 (PX-1)] TJ
            (Part) ' 0 0 (Quantity) "
            [-4000 (Mainte) 20 (nance) -278 (plan) -4000] TJ (PX-\0622\)) Tj
            /Span << /Lang (en) /MCID 0 >> BDC <504158> Tj EMC ET
            """);
        string input = pdf.Save(_folder);
        var result = await Translate(input);
        Assert.Equal(["Pièce", "Pompe", "Quantité"], Words(Out).Select(w => w.Text).Where(w => w is "Pièce" or "Pompe" or "Quantité").Order(StringComparer.Ordinal));
        Assert.Contains("Plan d'entretien", Pages(Out)[0]);
        foreach (string old in new[] { "Pump", "Part", "Quantity", "Maintenance" }) Assert.DoesNotContain(old, Pages(Out)[0]);
        AssertSamePlace(Words(input).First(w => w.Text.StartsWith("PX-1")), Words(Out).First(w => w.Text.StartsWith("PX-1")), 0.5);
        AssertSamePlace(Words(input).First(w => w.Text.StartsWith("PX-2")), Words(Out).First(w => w.Text.StartsWith("PX-2")), 0.5);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("characters"));
    }

    [Fact]
    public async Task Changes_a_drawing_that_pages_share_only_on_the_translated_page()
    {
        var pdf = new RawPdf();
        pdf.Form("Head", RawPdf.Text("Safety instructions", 60, 50) + RawPdf.Text("PX-100", 400, 50));
        pdf.Page("/Head Do\n" + RawPdf.Text("Pump", 60, 100));
        pdf.Page("/Head Do\n" + RawPdf.Text("Part", 60, 100));
        await Translate(pdf.Save(_folder), o => o.Pages = [1]);
        Assert.Equal(["Consignes de sécurité PX-100 Pompe", "Safety instructions PX-100 Part"], Pages(Out).Select(p => p));
    }

    /// One command can draw a translated and a kept text.
    [Fact]
    public async Task Sets_a_kept_text_again_when_it_shares_a_command_with_a_translated_one()
    {
        var pdf = new RawPdf();
        pdf.Page("BT /F1 12 Tf 60 700 Td [(Quantity) -9000 (PX-100)] TJ ET");
        string input = pdf.Save(_folder);
        await Translate(input);
        Assert.Equal("Quantité PX-100", Pages(Out)[0]);
        AssertSamePlace(Find(input, "PX-100"), Find(Out, "PX-100"), 1);
    }

    static RawPdf Formula()
    {
        var pdf = new RawPdf();
        pdf.Font("M", "CMMI10", new Dictionary<char, char>());
        pdf.Page(RawPdf.Text("The force", 60, 100, 12, "F2") + RawPdf.Text("F=ma", 132, 100, 12, "M") + RawPdf.Text("acts on the beam.", 163.2, 100, 12, "F2"));
        return pdf;
    }

    [Fact]
    public async Task Moves_a_formula_as_it_is()
    {
        Answer("La force de freinage <f1/> agit sur la poutre.");
        string input = Formula().Save(_folder);
        var result = await Translate(input);
        Assert.Contains("The force <f1>F=ma</f1> acts on the beam.", Prompt);
        double Left(string file, string letter) => Letters(file).First(l => l.Value == letter).StartBaseLine.X;
        Assert.InRange(Left(Out, "="), Find(Out, "freinage").BoundingBox.Right, Find(Out, "agit").BoundingBox.Left);
        Assert.Single(Letters(Out), l => l.Value == "="); // not left at the old place too
        Assert.Contains("CMMI10", Letters(Out).First(l => l.Value == "=").FontName); // the drawing of the original, not new text
        Assert.True(Left(Out, "=") > Left(input, "=") + 20);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task Reports_a_formula_that_the_reply_lost_and_keeps_it()
    {
        Answer("La force agit sur la poutre.");
        var result = await Translate(Formula().Save(_folder));
        Assert.Contains(result.Warnings, w => w.Contains("lost the place of a formula"));
        Assert.Single(Letters(Out), l => l.Value == "=");
    }

    static List<Letter> Letters(string path)
    {
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(path);
        return pdf.GetPage(1).Letters.ToList();
    }

    /// The file holds the letters in the order in which they are drawn, from left to right.
    [Theory]
    [InlineData("dcba", "שלום")]
    [InlineData("ba dcba", "שלום של")]
    [InlineData("dc 25.4 ba", "של 25.4 ום")]
    [InlineData("dc (PX) ba", "של (PX) ום")]
    [InlineData("ba mm 0.05 ± 25.4 dc", "ום 25.4 ± 0.05 mm של")]
    public async Task Reads_right_to_left_text_in_reading_order(string drawn, string read)
    {
        var letters = new Dictionary<char, char> { ['a'] = 'ש', ['b'] = 'ל', ['c'] = 'ו', ['d'] = 'ם', ['~'] = '±' };
        var pdf = new RawPdf();
        pdf.Font("H", "Hebrew", letters);
        pdf.Page(RawPdf.Text(drawn.Replace('±', '~').Replace("(", "\\(").Replace(")", "\\)"), 300, 100, 12, "H"));
        await Translate(pdf.Save(_folder));
        Assert.Equal(read, Assert.Single(FakeModels.Lines(Prompt)).Text);
    }

    /// "m²" with a small raised 2 in a font of its own size.
    [Fact]
    public async Task Keeps_a_raised_digit_raised()
    {
        var pdf = new RawPdf();
        pdf.Page(RawPdf.Text("Area of 25 m", 60, 100, 12, "F2") + RawPdf.Text("2", 60 + 12 * 7.2, 95, 7, "F2"));
        const string raised = @"25 m<(s\d+)>2</\1>";
        _models.Reply = r => r.Kind != "text" ? null : new
        {
            keep = Array.Empty<int>(),
            blocks = new[] { new { l = new[] { 0 }, a = "l", t = "Surface de " + Regex.Match(r.Prompt, raised).Value } },
        };
        await Translate(pdf.Save(_folder));
        Assert.Matches("Area of " + raised, Prompt);
        var letters = Letters(Out);
        Assert.InRange(letters[^1].StartBaseLine.Y - letters[^2].StartBaseLine.Y, 3, 7);
        Assert.True(letters[^1].PointSize < 0.7 * letters[^2].PointSize);
    }

    /// The file says blue, half transparent. What people see is light blue.
    [Fact]
    public async Task Uses_the_colour_that_the_page_shows()
    {
        string input = Path.Combine(_folder, "pale.pdf");
        using (var file = File.Create(input))
        using (var pdf = SKDocument.CreatePdf(file))
        {
            Samples.Text(pdf.BeginPage(595, 842), "Pump", 60, 100, 40, color: new SKColor(0, 0, 255, 100));
            pdf.EndPage();
            pdf.Close();
        }
        await Translate(input);
        var (r, g, b) = Letters(Out)[0].Color!.ToRGBValues();
        Assert.InRange(r, 0.5, 0.7);
        Assert.InRange(g, 0.5, 0.7);
        Assert.InRange(b, 0.95, 1);
    }

    [Fact]
    public async Task Removes_text_that_nobody_can_see_and_does_not_translate_it()
    {
        var pdf = new RawPdf();
        pdf.Page(RawPdf.Text("Old price", 60, 200) + "1 g 50 630 100 30 re f 0 g\n" + RawPdf.Text("Pump", 60, 100));
        await Translate(pdf.Save(_folder));
        Assert.Equal("Pump", Assert.Single(FakeModels.Lines(Prompt)).Text);
        Assert.Equal("Pompe", Pages(Out)[0]);
    }

    /// Decorative headings are drawn as shapes over the real text.
    [Fact]
    public async Task Reads_the_picture_when_a_large_heading_is_covered()
    {
        var pdf = new RawPdf();
        pdf.Page(RawPdf.Text("Safety instructions", 60, 200, 30) + "0.2 0.4 0.9 rg 50 630 400 50 re f 0 g\n" + RawPdf.Text("Close the main valve before you open the cover.", 60, 300));
        await Translate(pdf.Save(_folder));
        Assert.Contains(_models.Requests, r => r.Kind == "image");
    }

    [Fact]
    public async Task Shows_the_model_how_a_sentence_goes_on_across_pages()
    {
        var pdf = new RawPdf();
        pdf.Page(RawPdf.Text("Before you open the cover you have to close", 60, 760));
        pdf.Page(RawPdf.Text("the main valve and wait for five minutes.", 60, 60));
        pdf.Page(RawPdf.Text("This page starts with a sentence of its own.", 60, 60));
        await Translate(pdf.Save(_folder));
        string Of(string line) => _models.Requests.Single(r => r.Kind == "text" && FakeModels.Lines(r.Prompt).Any(l => l.Text.StartsWith(line))).Prompt;
        Assert.Contains("the main valve and wait for five minutes. …", Of("Before you open"));
        Assert.Contains("… Before you open the cover you have to close", Of("the main valve"));
        Assert.DoesNotContain("…", Of("This page"));
    }

    /// A code below a title is one cell with it, also when the reply calls it unchanged.
    [Fact]
    public async Task Keeps_a_code_below_its_title()
    {
        var pdf = new RawPdf();
        pdf.Page(RawPdf.Text("Pump", 100, 100, 12, "F2") + RawPdf.Text("(A4)", 100, 112, 12, "F2"));
        await Translate(pdf.Save(_folder));
        Word title = Find(Out, "Pompe"), code = Find(Out, "(A4)");
        Assert.InRange(code.BoundingBox.Centroid.X - title.BoundingBox.Centroid.X, -2, 2);
        Assert.InRange(title.Letters[0].StartBaseLine.Y - code.Letters[0].StartBaseLine.Y, 11, 16);
    }

    /// Two equal labels side by side. The reply gives each the second line of the other one.
    [Fact]
    public async Task Sorts_out_the_lines_of_two_equal_labels()
    {
        var pdf = new RawPdf();
        pdf.Page(string.Concat(new[] { 60, 360 }.Select(x => RawPdf.Text("Spare part", x, 100, 12, "F2") + RawPdf.Text("list", x, 114, 12, "F2"))));
        _models.Reply = r =>
        {
            if (r.Kind != "text") return null;
            var id = FakeModels.Lines(r.Prompt).Select(l => l.Id).ToList(); // left, right, left below, right below
            return new { keep = Array.Empty<int>(), blocks = new[] { new { l = new[] { id[0], id[3] }, a = "l", t = "Pièces" }, new { l = new[] { id[1], id[2] }, a = "l", t = "Pièces" } } };
        };
        await Translate(pdf.Save(_folder));
        Assert.Equal([60, 360], Words(Out).Select(w => (int)Math.Round(w.Letters[0].StartBaseLine.X)).Order());
    }

    /// A word that was divided at the end of a narrow cell is whole again elsewhere.
    [Fact]
    public async Task Joins_a_word_that_the_reply_copied_with_its_hyphen()
    {
        var pdf = new RawPdf();
        pdf.Page(RawPdf.Text("Part", 60, 100) + RawPdf.Text("Pump", 60, 200));
        _models.Dictionary = new Dictionary<string, string> { ["Part"] = "Une informa-tion et un sous-sol", ["Pump"] = "Cette information" };
        await Translate(pdf.Save(_folder));
        Assert.Contains("Une information et un sous-sol", Pages(Out)[0]);
    }

    /// Thai has no spaces, and a model can forget to mark the words.
    [Fact]
    public void Breaks_text_without_spaces()
    {
        const string text = "โปรดปิดวาล์วหลักก่อนเปิดฝาครอบและรอห้านาทีเพื่อให้แรงดันลดลง";
        var box = new SKRect(0, 0, 150, 200);
        var (layout, _, fits) = TextLayout.Fit([new Run(text, new TextStyle("Arial", 12, SKColors.Black, false, false, false))], box, box, "left", 1.2f, 1);
        Assert.True(fits);
        Assert.True(layout.Lines.Count > 1);
        Assert.All(layout.Lines, l => Assert.True(l.Width <= 150));
        Assert.Equal(text, string.Concat(layout.Lines.SelectMany(l => l.Items).Select(i => i.Text)));
    }

    [Fact]
    public async Task Keeps_the_words_of_a_list_entry_behind_its_mark()
    {
        var pdf = new RawPdf();
        pdf.Page(RawPdf.Text("1.", 60, 100) + RawPdf.Text("Close the main valve of the pump", 80, 100) + RawPdf.Text("before you open the cover.", 80, 115)
            + RawPdf.Rule(300, 80, 300, 200));
        Answer("1. Fermez la vanne principale de la pompe avant d'ouvrir le capot de protection.");
        string input = pdf.Save(_folder);
        await Translate(input);
        var words = Words(Out);
        AssertSamePlace(Find(input, "1."), Find(Out, "1."), 1);
        var rows = words.Where(w => w.Text != "1.").GroupBy(w => Math.Round(w.Letters[0].StartBaseLine.Y)).ToList();
        Assert.True(rows.Count >= 2);
        Assert.All(rows, row => Assert.InRange(row.Min(w => w.Letters[0].StartBaseLine.X), 79, 81));
    }

    [Fact]
    public async Task Sets_a_paragraph_with_straight_edges_with_straight_edges()
    {
        string[] lines = ["Close the main valve before opening the", "cover of the pump and wait five minutes", "until the pressure in the pipes is gone",
            "and the lamp on the panel is not lit or", "blinking. Then lift the cover."];
        var pdf = new RawPdf();
        pdf.Page(string.Concat(lines.Select((l, i) => RawPdf.Text(l, 60, 100 + 15 * i, 12, "F2"))));
        Answer("Fermez la vanne principale avant d'ouvrir le capot de la pompe et attendez cinq minutes que la pression dans les tuyaux soit retombée et que le voyant du panneau soit éteint. Soulevez ensuite le capot.");
        string input = pdf.Save(_folder);
        await Translate(input);
        var rows = Words(Out).GroupBy(w => Math.Round(w.Letters[0].StartBaseLine.Y)).OrderByDescending(g => g.Key).Select(g => (Left: g.Min(w => w.BoundingBox.Left), Right: g.Max(w => w.BoundingBox.Right))).ToList();
        Assert.True(rows.Count >= 4);
        double edge = 60 + lines[0].Length * 7.2;
        Assert.All(rows.SkipLast(1), r => Assert.InRange(r.Right, edge - 3, edge + 2));
        Assert.All(rows, r => Assert.InRange(r.Left, 59, 62));
        Assert.True(rows[^1].Right < edge - 10);
    }

    /// A tall, narrow cell where the original has one letter per line.
    [Fact]
    public async Task Turns_a_long_word_in_a_narrow_cell()
    {
        var pdf = new RawPdf();
        pdf.Page("STEP".Select((c, i) => RawPdf.Text($"{c}", 64, 130 + 14 * i, 12, "F2")).Aggregate("", (a, b) => a + b)
            + RawPdf.Rule(60, 80, 76, 80) + RawPdf.Rule(60, 220, 76, 220) + RawPdf.Rule(60, 80, 60, 220) + RawPdf.Rule(76, 80, 76, 220));
        Answer("Préparation", "c");
        await Translate(pdf.Save(_folder));
        var letters = Letters(Out);
        Assert.Equal("Préparation", string.Concat(letters.Select(l => l.Value)));
        Assert.All(letters, l => Assert.InRange(l.EndBaseLine.X - l.StartBaseLine.X, -0.1, 0.1)); // reads upwards
        Assert.All(letters, l => Assert.InRange(l.StartBaseLine.X, 60, 76));
    }

    [Fact]
    public async Task Draws_an_underline_as_long_as_the_new_text()
    {
        var pdf = new RawPdf();
        pdf.Page(RawPdf.Text("Part", 60, 100, 24, "F2") + RawPdf.Rule(60, 103, 60 + 4 * 14.4, 103) + RawPdf.Rule(60, 400, 300, 400));
        Answer("Pièces");
        await Translate(pdf.Save(_folder));
        using var picture = Render(Out);
        int Length(int y) => Enumerable.Range(0, picture.Width).Count(x => Enumerable.Range(y - 2, 5).Any(row => picture.GetPixel(x, row).Red < 170));
        var words = Words(Out);
        double width = words.Max(w => w.BoundingBox.Right) - words.Min(w => w.BoundingBox.Left);
        Assert.InRange(Length(104), width - 12, width + 6);
        Assert.InRange(Length(400), 238, 243); // a line of the page stays as it is
    }

    /// Text on its side, like the label of an axis.
    [Fact]
    public async Task Keeps_the_direction_of_turned_text()
    {
        var pdf = new RawPdf();
        pdf.Page("BT /F1 12 Tf 0 1 -1 0 100 400 Tm (Quantity) Tj ET");
        string input = pdf.Save(_folder);
        await Translate(input);
        var letters = Letters(Out);
        Assert.Equal("Quantité", string.Concat(letters.Select(l => l.Value)));
        Assert.All(letters, l => Assert.InRange(l.StartBaseLine.X, 97, 103));
        Assert.True(letters[^1].StartBaseLine.Y > letters[0].StartBaseLine.Y);
    }
}
