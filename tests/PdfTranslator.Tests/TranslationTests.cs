using PDFtoImage;
using SkiaSharp;
using UglyToad.PdfPig.Content;
using Xunit;
using Xunit.Abstractions;

namespace PdfTranslator.Tests;

public sealed class TranslationTests : IDisposable
{
    readonly FakeClaude _claude = new();
    readonly string _folder = Directory.CreateTempSubdirectory("pdf-translator-").FullName;
    readonly ITestOutputHelper _log;

    public TranslationTests(ITestOutputHelper log)
    {
        _log = log;
        Environment.SetEnvironmentVariable("ANTHROPIC_BASE_URL", _claude.Url); // xunit runs the tests of one class one after another
        Environment.SetEnvironmentVariable("ANTHROPIC_WORKSPACE_ID", null);
    }

    public void Dispose() { _claude.Dispose(); Directory.Delete(_folder, true); }

    string Out => Path.Combine(_folder, "out.pdf");

    TranslateOptions Options(Action<TranslateOptions>? change = null)
    {
        var options = new TranslateOptions { ApiKey = "fake-key", BatchPollSeconds = 1, Log = _log.WriteLine };
        change?.Invoke(options);
        return options;
    }

    Task<TranslationResult> Translate(string input, Action<TranslateOptions>? change = null) =>
        new DocumentTranslator(Options(change)).TranslateAsync(input, "French", Out);

    static List<string> Pages(string path)
    {
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(path);
        return pdf.GetPages().Select(p => string.Join(' ', p.GetWords().Select(w => w.Text))).ToList();
    }

    static Word Find(string path, string word)
    {
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(path);
        return pdf.GetPage(1).GetWords().First(w => w.Text == word);
    }

    static SKBitmap Render(string path)
    {
        using var file = File.OpenRead(path);
#pragma warning disable CA1416 // the tests run on desktop systems only
        return Conversion.ToImage(file, page: 0, options: new RenderOptions(Dpi: 72));
#pragma warning restore CA1416
    }

    [Fact]
    public async Task Replaces_the_text_on_every_page()
    {
        await Translate(Samples.Pdf(_folder));
        var pages = Pages(Out);
        Assert.Equal(2, pages.Count);
        Assert.Contains("Consignes de sécurité", pages[0]);
        Assert.Contains("Serrez toutes les vis à 25 Nm.", pages[0]);
        Assert.Contains("Remplacez le filtre tous les 6 mois.", pages[1]);
        foreach (string source in Samples.French.Keys) Assert.DoesNotContain(source, string.Join(' ', pages));
    }

    [Fact]
    public async Task Sets_the_translation_where_the_original_was()
    {
        string input = Samples.Pdf(_folder);
        await Translate(input);
        foreach (var (before, after) in new[] { ("Safety", "Consignes"), ("Close", "Fermez"), ("Quantity", "Quantité"), ("Pump", "Pompe") })
        {
            Word a = Find(input, before), b = Find(Out, after);
            Assert.InRange(b.BoundingBox.Left - a.BoundingBox.Left, -3, 3);
            Assert.InRange(b.Letters[0].StartBaseLine.Y - a.Letters[0].StartBaseLine.Y, -3, 3);
            Assert.InRange(b.Letters[0].PointSize / a.Letters[0].PointSize, 0.9, 1.1);
        }
    }

    [Fact]
    public async Task Leaves_drawings_as_they_are()
    {
        string input = Samples.Pdf(_folder);
        await Translate(input);
        using SKBitmap before = Render(input), after = Render(Out);
        Assert.Equal((before.Width, before.Height), (after.Width, after.Height));
        for (int y = (int)Samples.Banner.Top - 5; y < Samples.Banner.Bottom + 5; y++)
            for (int x = (int)Samples.Banner.Left - 5; x < Samples.Banner.Right + 5; x++)
                Assert.Equal(before.GetPixel(x, y), after.GetPixel(x, y));
        foreach (int y in new[] { 330, 360, 390 })
            for (int x = (int)Samples.Table.Left; x < Samples.Table.Right; x++)
                Assert.Equal(before.GetPixel(x, y), after.GetPixel(x, y));
    }

    /// Arabic letters join, so this needs the native HarfBuzz library of the platform.
    [Fact]
    public async Task Shapes_joined_scripts()
    {
        _claude.Reply = r => r.Kind == "text" ? FakeClaude.Translate(FakeClaude.Lines(r.Prompt), t => t.StartsWith("Consignes") ? "تعليمات السلامة" : t) : null;
        await new DocumentTranslator(Options()).TranslateAsync(Samples.Pdf(_folder), "Arabic", Out);
        Assert.Contains(Pages(Out)[0], c => c is >= '\u0600' and <= '\u06FF' or >= '\uFB50' and <= '\uFEFC');
    }

    [Fact]
    public async Task Embeds_only_the_letters_in_use()
    {
        await Translate(Samples.Pdf(_folder));
        using var pdf = PdfSharp.Pdf.IO.PdfReader.Open(Out, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        var fonts = pdf.Internals.GetAllObjects().OfType<PdfSharp.Pdf.PdfDictionary>().Where(d => d.Elements.ContainsKey("/FontFile2"))
            .Select(d => ((PdfSharp.Pdf.PdfDictionary)((PdfSharp.Pdf.Advanced.PdfReference)d.Elements["/FontFile2"]!).Value).Stream.Length).ToList();
        _log.WriteLine($"Fonts: {string.Join(", ", fonts)} bytes, file: {new FileInfo(Out).Length}");
        Assert.NotEmpty(fonts);
        Assert.True(fonts.Min() < 30_000);
    }

    [Fact]
    public async Task Second_run_is_free()
    {
        string input = Samples.Pdf(_folder);
        var first = await Translate(input);
        int sent = _claude.Requests.Count;
        var second = await Translate(input);
        Assert.True(first.Usage.CostUsd > 0);
        Assert.Equal(sent, _claude.Requests.Count);
        Assert.Equal(0, second.Usage.CostUsd);
        Assert.Equal(sent, second.Usage.CachedReplies);
    }

    [Fact]
    public async Task Asks_again_for_a_line_that_the_reply_left_out()
    {
        int left = 0;
        _claude.Reply = r =>
        {
            var lines = FakeClaude.Lines(r.Prompt);
            if (r.Kind != "text" || !lines.Any(l => l.Text.StartsWith("Tighten")) || Interlocked.Increment(ref left) > 1) return null;
            return FakeClaude.Translate(lines.Where(l => !l.Text.StartsWith("Tighten")));
        };
        await Translate(Samples.Pdf(_folder));
        Assert.True(left > 1);
        Assert.Contains("Serrez toutes les vis", Pages(Out)[0]);
    }

    [Fact]
    public async Task Reports_a_number_that_changed()
    {
        _claude.Reply = r => r.Kind == "text" ? FakeClaude.Translate(FakeClaude.Lines(r.Prompt), t => t.Replace("25", "52")) : null;
        var result = await Translate(Samples.Pdf(_folder));
        Assert.Contains(result.Warnings, w => w.Contains("different numbers"));
        Assert.True(File.Exists(Out + ".review.txt"));
    }

    [Fact]
    public async Task Translates_only_the_chosen_pages()
    {
        await Translate(Samples.Pdf(_folder), o => o.Pages = [2]);
        var pages = Pages(Out);
        Assert.Contains("Safety instructions", pages[0]);
        Assert.Contains("Plan d'entretien", pages[1]);
    }

    [Fact]
    public async Task Batch_gives_the_same_text_at_half_the_price()
    {
        var result = await Translate(Samples.Pdf(_folder), o => o.Batch = true);
        Assert.Contains("Consignes de sécurité", Pages(Out)[0]);
        var batched = _claude.Requests.Where(r => r.Batched).ToList();
        Assert.NotEmpty(batched);
        Assert.All(batched, r => Assert.False(r.Body.TryGetProperty("fallbacks", out _))); // the API declines a batch that has them
        Assert.All(result.Usage.Calls.Where(c => c.Batch), c => Assert.Equal((c with { Batch = false }).CostUsd / 2, c.CostUsd));
        Assert.Contains(result.Usage.Calls, c => c.Batch);
    }

    [Fact]
    public async Task Translates_text_inside_a_picture()
    {
        string input = Samples.Picture(_folder, out var ink);
        _claude.Reply = r =>
        {
            if (r.Kind != "image") return null;
            // The page may be drawn at another size than the file: the prompt gives the size.
            var size = System.Text.RegularExpressions.Regex.Match(r.Prompt, @"This (\d+)x(\d+) px");
            float k = int.Parse(size.Groups[1].Value) / 1000f;
            int[] box = [(int)(ink.Left * k), (int)(ink.Top * k), (int)(ink.Right * k), (int)(ink.Bottom * k)];
            return new { items = new[] { new { b = new[] { box }, s = "WARNING", t = "ATTENTION", a = "l", w = true } } };
        };
        await Translate(input);
        Assert.Contains("ATTENTION", Pages(Out)[0]);
    }

    [Fact]
    public async Task Reports_a_refusal_and_still_counts_its_cost()
    {
        _claude.StopReason = "refusal";
        var translator = new DocumentTranslator(Options());
        var error = await Assert.ThrowsAsync<TranslationException>(() => translator.TranslateAsync(Samples.Pdf(_folder), "French", Out));
        Assert.Contains("refusal", error.Message);
        Assert.True(translator.Usage.CostUsd > 0);
        Assert.False(File.Exists(Out));
    }

    [Theory]
    [InlineData("broken.pdf")]
    [InlineData("broken.png")]
    [InlineData("notes.txt")]
    public async Task Explains_a_file_it_cannot_read(string name)
    {
        string input = Path.Combine(_folder, name);
        File.WriteAllText(input, "not a document");
        await Assert.ThrowsAsync<TranslationException>(() => Translate(input));
        Assert.Empty(_claude.Requests);
    }

    [Theory]
    [InlineData("claude-opus-5-6", 24)]
    [InlineData("claude-sonnet-5-6", 12)]
    public void Knows_the_price_of_a_million_tokens(string model, int usd) =>
        Assert.Equal(usd, new ModelCall(DateTime.Now, "x", model, 1_000_000, 0, 0, 1_000_000).CostUsd);

    [Fact]
    public void Does_not_guess_the_price_of_an_unknown_model() =>
        Assert.Null(new ModelCall(DateTime.Now, "x", "some-model", 1, 0, 0, 1).CostUsd);
}
