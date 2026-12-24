using Xunit;

namespace PdfTranslator.Tests;

/// The file that keeps translations, so that text is paid for once.
[Trait("Category", "Corpus")]
public sealed class MemoryTests : IDisposable
{
    static readonly string Document = Path.Combine(AppContext.BaseDirectory, "Corpus", "documents", "chrome-article.pdf");
    readonly string _work = Directory.CreateTempSubdirectory("memory-").FullName;
    readonly List<string> _log = [];
    string Memory => Path.Combine(_work, "memory.jsonl");

    public void Dispose() => Directory.Delete(_work, true);

    /// Every run writes another file, so the replies kept beside an output are never what saves the request.
    async Task<(StandInModel Model, string[] Pages)> Translate(string name, string language = "Testish", StandInModel? model = null, string? document = null)
    {
        model ??= new StandInModel(StandInModel.Rule.Longer);
        string output = Path.Combine(_work, name + ".pdf");
        await new DocumentTranslator(new TranslateOptions { CustomProvider = model, Memory = Memory, Log = _log.Add }).TranslateAsync(document ?? Document, language, output);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(output);
        return (model, pdf.GetPages().Select(p => string.Join(" ", p.GetWords().Select(w => w.Text))).ToArray());
    }

    [Fact]
    public async Task A_second_run_takes_the_text_from_the_memory_and_gives_the_same_document()
    {
        var (first, before) = await Translate("first");
        Assert.Contains(first.Asked, name => name.EndsWith("-text"));
        Assert.True(File.ReadAllLines(Memory).Length > 10);

        var (second, after) = await Translate("second");
        // A passage in another style belongs to its page: those lines are asked for again, and nothing else.
        var asked = second.Prompts.Where(p => p.Name.Contains("-text")).SelectMany(p => StandInModel.RowTexts(p.Prompt)).ToList();
        Assert.InRange(asked.Count, 0, 5);
        Assert.All(asked, row => Assert.Contains("<s", row));
        Assert.Equal(before, after);
        Assert.Contains(_log, line => line.Contains("translation memory:") && line.Contains("page(s) taken from it, 0 new block(s)"));
    }

    [Fact]
    public async Task Only_what_is_not_in_the_memory_is_asked_for()
    {
        await Translate("first");
        var rows = File.ReadAllLines(Memory);
        File.WriteAllLines(Memory, rows.Where((_, n) => n % 4 != 0));

        var (second, _) = await Translate("second");
        var prompts = second.Prompts.Where(p => p.Name.EndsWith("-text")).ToList();
        Assert.NotEmpty(prompts);
        // The request of a page has the lines that were taken out of the memory, and not the others.
        int asked = prompts.Sum(p => StandInModel.Rows(p.Prompt));
        Assert.InRange(asked, 1, rows.Length / 2);
        Assert.Equal(rows.Length, File.ReadAllLines(Memory).Length);
    }

    [Fact]
    public async Task A_memory_filled_for_another_language_is_not_used()
    {
        await Translate("first");
        var (second, _) = await Translate("second", "Otherish");
        Assert.Contains(second.Asked, name => name.EndsWith("-text"));
    }

    [Fact]
    public async Task A_memory_filled_by_another_model_is_not_used()
    {
        await Translate("first");
        var (second, _) = await Translate("second", model: new StandInModel(StandInModel.Rule.Longer) { Model = "another" });
        Assert.Contains(second.Asked, name => name.EndsWith("-text"));
    }

    [Fact]
    public async Task Lines_of_the_file_that_cannot_be_read_are_skipped_and_counted()
    {
        await Translate("first");
        File.AppendAllLines(Memory, ["not json", "{\"s\":\"x\"}"]);
        var (second, _) = await Translate("second");
        Assert.InRange(second.Prompts.Where(p => p.Name.Contains("-text")).Sum(p => StandInModel.Rows(p.Prompt)), 0, 5);
        Assert.Contains(_log, line => line.Contains("2 line(s) that cannot be read were skipped"));
    }

    [Fact]
    public async Task A_translation_that_changes_a_number_is_not_remembered()
    {
        await Translate("first", model: new StandInModel(StandInModel.Rule.Longer) { Mistake = text => text + " 31337" });
        Assert.False(File.Exists(Memory) && File.ReadAllText(Memory).Contains("31337"));
    }
}
