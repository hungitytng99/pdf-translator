using Xunit;

namespace PdfTranslator.Tests;

/// One translation for each recurring term in the whole document.
public sealed class TermTests : DocumentTest
{
    /// Two pages with 20 different lines each. "Pressure valve" and the label "None" come back.
    static string Manual(string folder)
    {
        var pdf = new RawPdf();
        for (int page = 1; page <= 2; page++)
            pdf.Page(RawPdf.Text($"Open the pressure valve number {page}", 60, 60) + RawPdf.Text("None", 400, 60) + RawPdf.Text("None", 400, 90)
                + string.Concat(Enumerable.Range(0, 20).Select(i => RawPdf.Text($"Step {(char)('a' + i)} of part {page}", 60, 120 + 20 * i))));
        return pdf.Save(folder);
    }

    void Answer() => _models.Reply = r => r.Kind switch
    {
        "terms" => new
        {
            terms = new[]
            {
                new { source = "Pressure valve", target = "Soupape" }, new { source = "pressure valve", target = "Vanne" }, // the first one counts
                new { source = "valve", target = "clapet" }, new { source = "Turbine", target = "Turbine à gaz" }, // not in the document
            },
            labels = new[] { new { source = "None", target = "Aucun" }, new { source = "Step a of part 1", target = "Étape" } }, // the second one does not recur
        },
        "text" => FakeModels.Translate(FakeModels.Lines(r.Prompt), words: new Dictionary<string, string>
        {
            ["Open the pressure valve number 1"] = "Ouvrez la soupape numéro 1",
            ["Open the pressure valve number 2"] = "Ouvrez la vanne numéro 2",
            ["None"] = "Aucun",
        }),
        _ => null,
    };

    static string System(FakeModels.Request r) => string.Concat(r.Body.GetProperty("system").EnumerateArray().Select(x => x.GetProperty("text").GetString()));

    [Fact]
    public async Task Fixes_recurring_terms_first_and_reports_pages_that_do_not_use_them()
    {
        Answer();
        var result = await Translate(Manual(_folder));
        Assert.Equal(["Pressure valve = Soupape", "valve = clapet"], File.ReadAllLines(Out + ".glossary.txt"));
        Assert.Equal("terms", _models.Requests.First().Kind);
        Assert.All(_models.Requests.Where(r => r.Kind == "text"), r =>
        {
            Assert.Contains("Pressure valve = Soupape", System(r));
            Assert.Contains("None = Aucun", System(r));
            Assert.DoesNotContain("Turbine", System(r));
            Assert.DoesNotContain("Étape", System(r));
        });
        // Only the longer of two terms counts, and only on the page that says it in another way.
        string warning = Assert.Single(result.Warnings, w => w.StartsWith("Term"));
        Assert.Equal("Term \"Pressure valve\" is not always \"Soupape\": page 2.", warning);
    }

    [Fact]
    public async Task The_glossary_of_the_user_wins()
    {
        Answer();
        await Translate(Manual(_folder), o => o.Glossary = "pressure valve = robinet");
        Assert.DoesNotContain("Soupape", File.ReadAllText(Out + ".glossary.txt"));
        Assert.All(_models.Requests, r => Assert.Contains("pressure valve = robinet", System(r)));
    }

    [Fact]
    public async Task Does_not_ask_for_terms_when_switched_off_or_when_the_document_is_short()
    {
        await Translate(Manual(_folder), o => o.AutoTerms = false);
        await Translate(Samples.Pdf(_folder));
        Assert.DoesNotContain(_models.Requests, r => r.Kind == "terms");
    }
}
