using PdfSharp.Pdf.IO;
using SkiaSharp;
using Xunit;

namespace PdfTranslator.Tests;

/// What a file has besides its text: protection, turned pages, links, bookmarks.
public sealed class DocumentFeatureTests : DocumentTest
{
    string Protected(string owner, string user = "")
    {
        string path = Path.Combine(_folder, "protected.pdf");
        using var pdf = PdfReader.Open(Samples.Pdf(_folder), PdfDocumentOpenMode.Modify);
        pdf.SecuritySettings.OwnerPassword = owner;
        if (user != "") pdf.SecuritySettings.UserPassword = user;
        pdf.Save(path);
        return path;
    }

    [Fact]
    public async Task Translates_a_protected_file_with_its_owner_password()
    {
        await Translate(Protected("owner"), o => o.PdfPassword = "owner");
        Assert.Contains("Consignes de sécurité", Pages(Out)[0]);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(Out);
        Assert.False(pdf.IsEncrypted);
    }

    [Theory]
    [InlineData("", null, "Set PDF_PASSWORD")]
    [InlineData("", "wrong", "is not the owner")]
    [InlineData("reader", null, "Set PDF_PASSWORD")] // cannot even be opened
    [InlineData("reader", "reader", "is not the owner")] // may be read, but not changed
    public async Task Explains_a_missing_or_wrong_password(string user, string? password, string message)
    {
        var error = await Assert.ThrowsAsync<TranslationException>(() => Translate(Protected("owner", user), o => o.PdfPassword = password));
        Assert.Contains(message, error.Message);
        Assert.Empty(_models.Requests);
    }

    /// The page is drawn turned in the file, so that it is upright on the screen.
    [Theory]
    [InlineData(0, "")]
    [InlineData(90, "")]
    [InlineData(180, "")]
    [InlineData(270, "")]
    [InlineData(0, "/CropBox [40 50 555 792]")]
    [InlineData(90, "/CropBox [40 50 555 792]")]
    public async Task Sets_the_text_upright_on_turned_and_cropped_pages(int rotate, string crop)
    {
        var (left, bottom, width, height) = crop == "" ? (0, 0, 595, 842) : (40, 50, 515, 742);
        string At(string text, int x, int y) // counted from the top left of the page as it is shown
        {
            var (px, py, matrix) = rotate switch
            {
                90 => (left + y, bottom + x, "0 1 -1 0"),
                180 => (left + width - x, bottom + y, "-1 0 0 -1"),
                270 => (left + width - y, bottom + height - x, "0 -1 1 0"),
                _ => (left + x, bottom + height - y, "1 0 0 1"),
            };
            return $"BT /F1 14 Tf {matrix} {px} {py} Tm ({text}) Tj ET\n";
        }
        var pdf = new RawPdf();
        pdf.Page(At("Pump", 80, 100) + At("Maintenance plan", 80, 300) + At("PX-100", 300, 300), $"/Rotate {rotate} {crop}");
        string input = pdf.Save(_folder);
        await Translate(input);

        using (SKBitmap before = Render(input), after = Render(Out)) Assert.Equal((before.Width, before.Height), (after.Width, after.Height));
        AssertSamePlace(Find(input, "Pump"), Find(Out, "Pompe"));
        AssertSamePlace(Find(input, "Maintenance"), Find(Out, "Plan"));
        AssertSamePlace(Find(input, "PX-100"), Find(Out, "PX-100"));
        using var picture = Render(Out);
        Assert.False(Samples.Ink(Part(picture, new(75, 85, 130, 105))).IsEmpty); // seen on the screen too, not only in the text layer
        Assert.DoesNotContain("Maintenance", Pages(Out)[0]);
    }

    static SKBitmap Part(SKBitmap from, SKRectI area)
    {
        var part = new SKBitmap(area.Width, area.Height);
        from.ExtractSubset(part, area);
        return part;
    }

    [Fact]
    public async Task Moves_a_link_with_its_words()
    {
        var pdf = new RawPdf();
        double x = 60 + 12 * 0.6 * "See the ".Length;
        int link = pdf.Add(FormattableString.Invariant($"<< /Type /Annot /Subtype /Link /Border [0 0 0] /Rect [{x} 698 {x + 6 * 7.2} 712] /QuadPoints [0 0 1 0 0 1 1 1] /A << /S /URI /URI (https://example.com) >> >>"));
        pdf.Page(RawPdf.Text("See the manual for more about the pump.", 60, 142, 12, "F2"), $"/Annots [{link} 0 R]");
        _models.Reply = r =>
        {
            if (r.Kind != "text") return null;
            string tag = System.Text.RegularExpressions.Regex.Match(r.Prompt, @"<(s\d+)>manual</\1>").Groups[1].Value;
            Assert.NotEqual("", tag);
            return new { keep = Array.Empty<int>(), blocks = new[] { new { l = new[] { 0 }, a = "l", t = $"Pour la pompe, lisez le <{tag}>mode d'emploi</{tag}>." } } };
        };
        await Translate(pdf.Save(_folder));

        using var result = PdfReader.Open(Out, PdfDocumentOpenMode.Import);
        var annotation = result.Pages[0].Elements.GetArray("/Annots")!.Elements.GetDictionary(0)!;
        Assert.Equal("https://example.com", annotation.Elements.GetDictionary("/A")!.Elements.GetString("/URI"));
        Assert.False(annotation.Elements.ContainsKey("/QuadPoints")); // these would still point to the old place
        var area = annotation.Elements.GetRectangle("/Rect");
        var (first, last, before) = (Find(Out, "mode").BoundingBox, Words(Out).First(w => w.Text.StartsWith("d'emploi")).BoundingBox, Find(Out, "le").BoundingBox);
        Assert.InRange(area.X1, before.Right, first.Left + 1);
        Assert.InRange(area.X2, last.Left + 20, last.Right + 2);
        Assert.InRange(first.Centroid.Y, area.Y1, area.Y2);
    }

    /// Links are stored in the direction of the file, not in that of the screen.
    [Theory]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public async Task Moves_a_link_on_a_turned_page(int rotate)
    {
        const int left = 40, bottom = 50, width = 515, height = 742; // the part of the page that is shown
        // From a place on the screen, counted from the top left, to the file.
        (double X, double Y) At(double x, double y) => rotate switch
        {
            90 => (left + y, bottom + x),
            180 => (left + width - x, bottom + y),
            _ => (left + width - y, bottom + height - x),
        };
        string matrix = rotate switch { 90 => "0 1 -1 0", 180 => "-1 0 0 -1", _ => "0 -1 1 0" };
        var pdf = new RawPdf();
        var (start, a, b) = (At(80, 100), At(80, 88), At(80 + 4 * 7.2, 102));
        int link = pdf.Add(FormattableString.Invariant($"<< /Type /Annot /Subtype /Link /Border [0 0 0] /Rect [{Math.Min(a.X, b.X)} {Math.Min(a.Y, b.Y)} {Math.Max(a.X, b.X)} {Math.Max(a.Y, b.Y)}] /A << /S /URI /URI (https://example.com) >> >>"));
        pdf.Page($"BT /F2 12 Tf {matrix} {start.X} {start.Y} Tm (Pump and more) Tj ET", $"/Rotate {rotate} /CropBox [{left} {bottom} {left + width} {bottom + height}] /Annots [{link} 0 R]");
        _models.Reply = r => r.Kind != "text" ? null : new
        {
            keep = Array.Empty<int>(),
            blocks = new[] { new { l = new[] { 0 }, a = "l", t = System.Text.RegularExpressions.Regex.Match(r.Prompt, @"<(s\d+)>Pump</\1>").Value.Replace("Pump", "Pompe") + " et plus" } },
        };
        await Translate(pdf.Save(_folder));

        Assert.Equal("Pompe et plus", Pages(Out)[0]);
        using var result = PdfReader.Open(Out, PdfDocumentOpenMode.Import);
        var area = result.Pages[0].Elements.GetArray("/Annots")!.Elements.GetDictionary(0)!.Elements.GetRectangle("/Rect");
        var (first, last) = (At(80, 100), At(80 + 5 * 7.2, 100)); // "Pompe" is one letter longer
        double[] along = rotate == 180 ? [area.X1, area.X2, first.X, last.X] : [area.Y1, area.Y2, first.Y, last.Y];
        Assert.Equal(Math.Min(along[2], along[3]), Math.Min(along[0], along[1]), 1.5);
        Assert.Equal(Math.Max(along[2], along[3]), Math.Max(along[0], along[1]), 1.5);
        var (low, high, line) = rotate == 180 ? (area.Y1, area.Y2, first.Y) : (area.X1, area.X2, first.X);
        Assert.InRange(line, low - 0.5, high + 0.5);
    }

    [Fact]
    public async Task Translates_the_title_and_the_bookmarks()
    {
        var pdf = new RawPdf { Info = "/Title (Pump manual)" };
        pdf.Page(RawPdf.Text("Pump", 60, 100));
        // Two at the top, one below the first.
        int outline = pdf.Add("");
        string Item(string title, string more) => $"<< /Title ({title}) /Parent {outline} 0 R /Dest [{pdf.PageObject(1)} 0 R /Fit] {more} >>";
        int one = outline + 1;
        pdf.Add(Item("Safety", $"/Next {one + 2} 0 R /First {one + 1} 0 R /Last {one + 1} 0 R /Count 1"));
        pdf.Add(Item("Valves", "").Replace($"/Parent {outline}", $"/Parent {one}"));
        pdf.Add(Item("PX-100", $"/Prev {one} 0 R"));
        pdf.Change(outline, _ => $"<< /Type /Outlines /Count 3 /First {one} 0 R /Last {one + 2} 0 R >>");
        pdf.Catalog = $"/Outlines {outline} 0 R";
        _models.Reply = r => r.Kind != "titles" ? null : new
        {
            titles = new object[] { new { i = 0, t = "Manuel de la pompe" }, new { i = 1, t = "Sécurité" }, new { i = 2, t = "Vannes" }, new { i = 99, t = "Rien" } },
        };
        await Translate(pdf.Save(_folder));

        using var result = UglyToad.PdfPig.PdfDocument.Open(Out);
        Assert.True(result.TryGetBookmarks(out var bookmarks));
        Assert.Equal(["Sécurité", "Vannes", "PX-100"], bookmarks.GetNodes().Select(n => n.Title));
        Assert.Equal("Manuel de la pompe", result.Information.Title);
    }
}
