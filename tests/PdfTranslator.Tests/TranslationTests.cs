using SkiaSharp;
using UglyToad.PdfPig.Content;
using Xunit;

namespace PdfTranslator.Tests;

public sealed class TranslationTests : DocumentTest
{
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
            AssertSamePlace(a, b);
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
        _models.Reply = r => r.Kind == "text" ? FakeModels.Translate(FakeModels.Lines(r.Prompt), t => t.StartsWith("Consignes") ? "تعليمات السلامة" : t) : null;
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
        Assert.NotEmpty(fonts);
        Assert.True(fonts.Min() < 30_000);
    }

    [Fact]
    public async Task Second_run_is_free()
    {
        string input = Samples.Pdf(_folder);
        var first = await Translate(input);
        int sent = _models.Requests.Count;
        var second = await Translate(input);
        Assert.True(first.Usage.CostUsd > 0);
        Assert.Equal(sent, _models.Requests.Count);
        Assert.Equal(0, second.Usage.CostUsd);
        Assert.Equal(sent, second.Usage.CachedReplies);
    }

    [Fact]
    public async Task Asks_again_for_a_line_that_the_reply_left_out()
    {
        int left = 0;
        _models.Reply = r =>
        {
            var lines = FakeModels.Lines(r.Prompt);
            if (r.Kind != "text" || !lines.Any(l => l.Text.StartsWith("Tighten")) || Interlocked.Increment(ref left) > 1) return null;
            return FakeModels.Translate(lines.Where(l => !l.Text.StartsWith("Tighten")));
        };
        await Translate(Samples.Pdf(_folder));
        Assert.True(left > 1);
        Assert.Contains("Serrez toutes les vis", Pages(Out)[0]);
    }

    [Fact]
    public async Task Reports_a_number_that_changed()
    {
        _models.Reply = r => r.Kind == "text" ? FakeModels.Translate(FakeModels.Lines(r.Prompt), t => t.Replace("25", "52")) : null;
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
    public async Task Reports_a_refusal_and_still_counts_its_cost()
    {
        _models.StopReason = "refusal";
        var translator = new DocumentTranslator(Options());
        var error = await Assert.ThrowsAsync<TranslationException>(() => translator.TranslateAsync(Samples.Pdf(_folder), "French", Out));
        Assert.Contains("refusal", error.Message);
        Assert.True(translator.Usage.CostUsd > 0);
        Assert.False(File.Exists(Out));
    }

    /// When another model steps in, both are paid for.
    [Fact]
    public async Task Counts_every_model_that_worked_on_a_reply()
    {
        object Attempt(string type, string model, int output) => new { type, model, input_tokens = 1000, output_tokens = output, cache_creation_input_tokens = 20, cache_read_input_tokens = 300 };
        _models.Usage = new { output_tokens = 70, iterations = new[] { Attempt("message", "claude-opus-5-6", 5), Attempt("fallback_message", "claude-opus-4-8", 70) } };
        var usage = (await Translate(Samples.Pdf(_folder), o => o.Pages = [1])).Usage;
        Assert.Equal([("claude-opus-5-6", 5L), ("claude-opus-4-8", 70L)], usage.Calls.Select(c => (c.Model, c.Output)));
        Assert.All(usage.Calls, c => Assert.Equal((1000, 20, 300), (c.Input, c.CacheWrite, c.CacheRead)));
        Assert.Contains("claude-opus-4-8: ", usage.ToString());
        Assert.Equal(3, File.ReadAllLines(Out + ".usage.csv").Length);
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
        Assert.Empty(_models.Requests);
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
