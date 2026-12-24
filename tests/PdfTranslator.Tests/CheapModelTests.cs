using Xunit;

namespace PdfTranslator.Tests;

/// A cheaper model that goes first: what it may decide, and what the main model still does.
[Trait("Category", "Corpus")]
public sealed class CheapModelTests : IDisposable
{
    static readonly string Documents = Path.Combine(AppContext.BaseDirectory, "Corpus", "documents");
    readonly string _work = Directory.CreateTempSubdirectory("cheap-").FullName;
    readonly List<string> _log = [];
    readonly StandInModel _main = new(StandInModel.Rule.Longer) { Model = "main" };

    public void Dispose() => Directory.Delete(_work, true);

    async Task<string[]> Translate(string document, StandInModel cheap, Action<TranslateOptions>? change = null)
    {
        string output = Path.Combine(_work, "out.pdf");
        var options = new TranslateOptions { CustomProvider = _main, CustomCheapProvider = cheap, Log = _log.Add };
        change?.Invoke(options);
        await new DocumentTranslator(options).TranslateAsync(Path.Combine(Documents, document), "Testish", output);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(output);
        return pdf.GetPages().Select(p => string.Join(" ", p.GetWords().Select(w => w.Text))).ToArray();
    }

    [Fact]
    public async Task A_picture_without_text_is_not_sent_to_the_main_model()
    {
        var cheap = new StandInModel(StandInModel.Rule.Longer) { Model = "cheap", SeesText = false };
        await Translate("scan-straight.png", cheap);
        Assert.Contains("page-001-look", cheap.Asked);
        Assert.DoesNotContain(_main.Asked, name => name.Contains("-image"));
        Assert.Contains(_log, line => line.Contains("cheap went first: 1 page picture(s) without text to translate"));
    }

    [Fact]
    public async Task A_picture_with_text_is_read_by_the_main_model()
    {
        var cheap = new StandInModel(StandInModel.Rule.Longer) { Model = "cheap", SeesText = true };
        await Translate("scan-straight.png", cheap);
        Assert.Contains(_main.Asked, name => name.StartsWith("page-001-image"));
        Assert.DoesNotContain(cheap.Asked, name => name.Contains("-image"));
    }

    [Fact]
    public async Task A_picture_is_read_when_the_cheaper_model_gives_no_answer()
    {
        var cheap = new StandInModel(StandInModel.Rule.Longer) { Model = "cheap", Refuses = name => name.EndsWith("-look") };
        await Translate("scan-straight.png", cheap);
        Assert.Contains(_main.Asked, name => name.StartsWith("page-001-image"));
    }

    [Fact]
    public async Task A_translation_of_the_cheaper_model_stands_when_nothing_is_wrong_with_it()
    {
        var cheap = new StandInModel(StandInModel.Rule.Longer) { Model = "cheap" };
        var pages = await Translate("chrome-article.pdf", cheap);
        Assert.Contains('é', pages[0]);
        Assert.DoesNotContain(_main.Asked, name => name.Contains("-text"));
        Assert.Contains(cheap.Asked, name => name == "page-001-text");
        // The terms of the whole document stay with the main model.
        Assert.Contains("terms", _main.Asked);
        Assert.DoesNotContain("terms", cheap.Asked);
    }

    [Fact]
    public async Task The_main_model_translates_again_when_the_cheaper_one_changes_a_number()
    {
        var cheap = new StandInModel(StandInModel.Rule.Longer) { Model = "cheap", Mistake = text => text + " 31337" };
        var pages = await Translate("chrome-article.pdf", cheap);
        Assert.Contains("page-001-text", _main.Asked);
        Assert.All(pages, page => Assert.DoesNotContain("31337", page));
        Assert.Contains('é', pages[0]);
        Assert.Contains(_log, line => line.Contains("done again by main"));
    }

    [Fact]
    public async Task The_main_model_translates_when_the_cheaper_one_only_repeats_the_page()
    {
        await Translate("chrome-article.pdf", new StandInModel(StandInModel.Rule.Unchanged) { Model = "cheap" });
        Assert.Contains("page-001-text", _main.Asked);
    }

    [Fact]
    public async Task The_main_model_translates_when_the_cheaper_one_says_that_the_whole_page_stays()
    {
        var pages = await Translate("chrome-article.pdf", new StandInModel(StandInModel.Rule.Longer) { Model = "cheap", KeepsEverything = true });
        Assert.Contains("page-001-text", _main.Asked);
        Assert.Contains('é', pages[0]);
    }

    [Fact]
    public async Task The_main_model_translates_when_the_cheaper_one_declines()
    {
        var cheap = new StandInModel(StandInModel.Rule.Longer) { Model = "cheap", Refuses = name => name.EndsWith("-text") };
        var pages = await Translate("chrome-article.pdf", cheap);
        Assert.Contains("page-001-text", _main.Asked);
        Assert.Contains('é', pages[0]);
    }

    [Fact]
    public async Task A_cheaper_model_and_a_batch_together_are_refused_with_an_explanation()
    {
        var e = await Assert.ThrowsAsync<TranslationException>(() => Translate("chrome-article.pdf", new StandInModel(StandInModel.Rule.Longer), o => o.Batch = true));
        Assert.Contains("--cheap-model or --batch", e.Message);
    }
}
