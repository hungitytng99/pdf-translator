using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using PDFtoImage;
using SkiaSharp;
using Xunit;

namespace PdfTranslator.Tests;

/// Runs every document in Corpus/documents through the library with a stand-in model and compares the result with
/// what Corpus/baseline.tsv recorded. A document may get better; it must not get worse.
/// To record the baseline again after an intended change: CORPUS_RECORD=1 dotnet test --filter Category=Corpus
[Trait("Category", "Corpus")]
public sealed partial class CorpusTests : IDisposable
{
    const int MostPages = 8; // of a long document, only these are translated and compared
    static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Corpus");
    static readonly object Recording = new();
    readonly string _work = Directory.CreateTempSubdirectory("pdf-translator-corpus-").FullName;

    public void Dispose() => Directory.Delete(_work, true);

    public static TheoryData<string> Documents()
    {
        var data = new TheoryData<string>();
        foreach (string file in Directory.GetFiles(Path.Combine(Folder, "documents")).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)) data.Add(file);
        return data;
    }

    /// <param name="Outcome">done, refused (with an explanation) or crashed (any other error)</param>
    /// <param name="Ink">with unchanged text: percent of the dark pixels that have no partner within 2 pixels in the other picture</param>
    /// <param name="Lost">with unchanged text: words of the document that the result no longer holds</param>
    /// <param name="Left">with every word changed: words of the document that the result still holds</param>
    sealed record Measure(string Outcome, double Ink = 0, int Lost = 0, int Left = 0)
    {
        public int Rank => Array.IndexOf(["done", "refused", "crashed"], Outcome);
        public string Row(string name) => string.Join('\t', name, Outcome, Ink.ToString("0.0", CultureInfo.InvariantCulture), Lost, Left);
    }

    static Dictionary<string, Measure> Baseline(string file) => File.Exists(file)
        ? File.ReadLines(file).Skip(1).Select(l => l.Split('\t')).Where(c => c.Length == 5)
            .ToDictionary(c => c[0], c => new Measure(c[1], double.Parse(c[2], CultureInfo.InvariantCulture), int.Parse(c[3]), int.Parse(c[4])))
        : [];

    static string SourceFolder([CallerFilePath] string path = "") => Path.Combine(Path.GetDirectoryName(path)!, "Corpus");

    [Theory]
    [MemberData(nameof(Documents))]
    public async Task A_document_is_no_worse_than_recorded(string name)
    {
        string input = Path.Combine(Folder, "documents", name);
        var (same, fonts) = await Run(input, StandInModel.Rule.Unchanged);
        var (longer, _) = same is null ? await Run(input, StandInModel.Rule.Longer) : (same, false);
        var now = same is null && longer is null ? Compare(input) : new Measure(same ?? longer!);

        if (Environment.GetEnvironmentVariable("CORPUS_RECORD") == "1")
        {
            lock (Recording)
            {
                string file = Path.Combine(SourceFolder(), "baseline.tsv");
                var all = Baseline(file);
                all[name] = now;
                File.WriteAllLines(file, all.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => r.Value.Row(r.Key)).Prepend("document\toutcome\tink\tlost\tleft"));
            }
            return;
        }

        Assert.True(Baseline(Path.Combine(Folder, "baseline.tsv")).TryGetValue(name, out var before), $"{name} is not in Corpus/baseline.tsv. Record it with CORPUS_RECORD=1.");
        Assert.True(now.Rank <= before!.Rank, $"{name}: was '{before.Outcome}', is now '{now.Outcome}'.");
        // Without the fonts for its scripts the page looks different on this machine: the numbers say nothing then.
        if (now.Outcome != "done" || before.Outcome != "done" || fonts) return;
        Assert.True(now.Ink <= before.Ink + 3, $"{name}: with unchanged text {now.Ink:0.0}% of the page looks different; it was {before.Ink:0.0}%.");
        Assert.True(now.Lost <= before.Lost + 5 + before.Lost / 10, $"{name}: with unchanged text {now.Lost} words are lost; it was {before.Lost}.");
        Assert.True(now.Left <= before.Left + 5 + before.Left / 10, $"{name}: {now.Left} words were not replaced; it was {before.Left}.");
    }

    string Output(StandInModel.Rule rule) => Path.Combine(_work, rule + ".pdf");

    /// <returns>null when the document was written, else how it failed; and whether a font was missing</returns>
    async Task<(string? Failure, bool FontsMissing)> Run(string input, StandInModel.Rule rule, StandInModel? model = null)
    {
        var options = new TranslateOptions { CustomProvider = model ?? new StandInModel(rule), Pages = PagesOf(input), Log = _ => { } };
        try
        {
            var result = await new DocumentTranslator(options).TranslateAsync(input, "Testish", Output(rule));
            return (null, result.Warnings.Any(w => w.Contains("needs a font that is not installed")));
        }
        catch (TranslationException) { return ("refused", false); }
        catch (Exception e) when (e is not OutOfMemoryException) { return ("crashed", false); }
    }

    static HashSet<int>? PagesOf(string input)
    {
        if (!input.EndsWith(".pdf")) return null;
        try
        {
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(input);
            return pdf.NumberOfPages > MostPages ? Enumerable.Range(1, MostPages).ToHashSet() : null;
        }
        catch (Exception) { return null; } // the library says what is wrong with the file
    }

    Measure Compare(string input)
    {
        var after = Pictures(Output(StandInModel.Rule.Unchanged));
        var before = input.EndsWith(".pdf") ? Pictures(input) : Picture(input, after[0]);
        long differ = 0, ink = 0;
        foreach (var (a, b) in before.Zip(after))
        {
            int w = Math.Min(a.Width, b.Width), h = Math.Min(a.Height, b.Height);
            bool[] x = Dark(a, w, h), y = Dark(b, w, h), nearX = Grow(x, w, h), nearY = Grow(y, w, h);
            for (int i = 0; i < x.Length; i++)
            {
                if (x[i]) { ink++; if (!nearY[i]) differ++; }
                if (y[i]) { ink++; if (!nearX[i]) differ++; }
            }
        }
        foreach (var picture in before.Concat(after)) picture.Dispose();
        if (!input.EndsWith(".pdf")) return new("done", 100.0 * differ / Math.Max(1, ink));

        var source = Words(input);
        var same = Words(Output(StandInModel.Rule.Unchanged));
        var longer = Words(Output(StandInModel.Rule.Longer));
        int lost = source.Sum(w => Math.Max(0, w.Value - same.GetValueOrDefault(w.Key)));
        int left = source.Where(w => Letters().IsMatch(w.Key) && w.Key.IndexOfAny(StandInModel.Changed.ToCharArray()) >= 0).Sum(w => Math.Min(w.Value, longer.GetValueOrDefault(w.Key)));
        return new("done", 100.0 * differ / Math.Max(1, ink), lost, left);
    }

    [GeneratedRegex(@"^\p{L}{2,}$")] private static partial Regex Letters();
    [GeneratedRegex(@"\p{L}+|\S")] private static partial Regex Parts();

    /// Runs of letters, and every other sign on its own, with how often each occurs.
    static Dictionary<string, int> Words(string path)
    {
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(path);
        return pdf.GetPages().Take(MostPages).SelectMany(p => p.GetWords()).SelectMany(w => Parts().Matches(w.Text).Select(m => m.Value))
            .GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());
    }

    static List<SKBitmap> Pictures(string path)
    {
        using var file = File.OpenRead(path);
#pragma warning disable CA1416 // the tests run on desktop systems only
        return Conversion.ToImages(file, options: new RenderOptions(Dpi: 60)).Take(MostPages).ToList();
#pragma warning restore CA1416
    }

    /// A picture file at the size of the page it became. One that is stored turned is not compared.
    static List<SKBitmap> Picture(string path, SKBitmap page)
    {
        using var codec = SKCodec.Create(path);
        if (codec.EncodedOrigin != SKEncodedOrigin.TopLeft) return [];
        using var full = SKBitmap.Decode(codec);
        return [full.Resize(new SKImageInfo(page.Width, page.Height, SKColorType.Rgba8888, SKAlphaType.Premul), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))];
    }

    static bool[] Dark(SKBitmap picture, int width, int height)
    {
        var dark = new bool[width * height];
        var pixels = picture.Pixels;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                var c = pixels[y * picture.Width + x];
                // a transparent pixel is paper
                dark[y * width + x] = c.Alpha > 0 && (c.Red * 299 + c.Green * 587 + c.Blue * 114) / 1000 * c.Alpha / 255 + (255 - c.Alpha) < 150;
            }
        return dark;
    }

    /// Every pixel that has a dark one within 2 pixels.
    static bool[] Grow(bool[] dark, int width, int height)
    {
        var near = new bool[dark.Length];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                if (!dark[y * width + x]) continue;
                for (int v = Math.Max(0, y - 2); v <= Math.Min(height - 1, y + 2); v++)
                    for (int u = Math.Max(0, x - 2); u <= Math.Min(width - 1, x + 2); u++) near[v * width + u] = true;
            }
        return near;
    }

    [Fact]
    public async Task Sets_28_writing_systems_without_failing()
    {
        var sentences = File.ReadAllLines(Path.Combine(Folder, "scripts.txt"));
        Assert.Equal(28, sentences.Length);
        var (failure, _) = await Run(Path.Combine(Folder, "documents", "chrome-scripts.pdf"), StandInModel.Rule.Sentences, new StandInModel(StandInModel.Rule.Sentences, sentences));
        Assert.Null(failure);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(Output(StandInModel.Rule.Sentences));
        Assert.Equal(2, pdf.NumberOfPages);
        // Scripts whose fonts every desktop system has must be in the text of the result.
        string text = string.Join(' ', pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text));
        Assert.Contains("Перед", text);
        Assert.Contains("αντλία", text);
    }

    [Theory]
    [InlineData("scan.tif", new byte[] { 0x49, 0x49, 0x2A, 0x00, 8, 0, 0, 0 })]
    [InlineData("scan.bmp", new byte[] { 0x42, 0x4D, 0, 0, 0, 0, 0, 0 })]
    public async Task A_file_type_it_cannot_read_is_refused_with_an_explanation(string name, byte[] start)
    {
        string input = Path.Combine(_work, name);
        File.WriteAllBytes(input, start);
        var e = await Assert.ThrowsAsync<TranslationException>(() => new DocumentTranslator(new TranslateOptions { CustomProvider = new StandInModel(StandInModel.Rule.Unchanged) }).TranslateAsync(input, "Testish", Output(StandInModel.Rule.Unchanged)));
        Assert.Contains("Unsupported file type", e.Message);
    }

    [Fact]
    public async Task A_page_the_model_declines_stays_as_it_is_and_the_others_are_translated()
    {
        string input = Path.Combine(Folder, "documents", "chrome-article.pdf"), output = Output(StandInModel.Rule.Longer);
        var model = new StandInModel(StandInModel.Rule.Longer) { Refuses = name => name == "page-002-text" };
        var result = await new DocumentTranslator(new TranslateOptions { CustomProvider = model }).TranslateAsync(input, "Testish", output);

        Assert.Contains(result.Warnings, w => w.StartsWith("Page 2 was not translated and is left as it was.") && w.Contains("refusal"));
        Assert.DoesNotContain(result.Warnings, w => w.StartsWith("Page 1 was not translated"));
        Assert.Contains("Page 2 was not translated", File.ReadAllText(output + ".review.txt"));
        using var before = UglyToad.PdfPig.PdfDocument.Open(input);
        using var after = UglyToad.PdfPig.PdfDocument.Open(output);
        static List<string> Text(UglyToad.PdfPig.PdfDocument pdf, int page) => pdf.GetPage(page).GetWords().Select(w => w.Text).ToList();
        Assert.Equal(Text(before, 2), Text(after, 2));
        Assert.NotEqual(Text(before, 1), Text(after, 1));
        Assert.Contains(Text(after, 1), w => w.Contains('é'));
    }

    [Fact]
    public async Task A_model_that_declines_every_page_fails_the_document()
    {
        var model = new StandInModel(StandInModel.Rule.Unchanged) { Refuses = name => name.EndsWith("-text") };
        var (failure, _) = await Run(Path.Combine(Folder, "documents", "chrome-article.pdf"), StandInModel.Rule.Unchanged, model);
        Assert.Equal("refused", failure);
        Assert.False(File.Exists(Output(StandInModel.Rule.Unchanged)));
    }

    /// Text that the library leaves out must be named in the review list: nothing is skipped in silence.
    [Theory]
    [InlineData("raw-acroform.pdf", "form field")]
    [InlineData("raw-acroform.pdf", "comment")]
    [InlineData("var-comment.pdf", "1 comment with text: not translated")]
    [InlineData("raw-layers.pdf", "cannot be seen on the page")]
    [InlineData("raw-clip-text.pdf", "\"CLIPPED\" is text that cuts a shape out of a picture")]
    [InlineData("chrome-svgtext.pdf", "follows a curve")]
    [InlineData("raw-ocr-layer.pdf", "Page 1: the text layer that is never drawn")]
    public async Task Text_that_is_left_out_is_on_the_review_list(string name, string expected)
    {
        var result = await new DocumentTranslator(new TranslateOptions { CustomProvider = new StandInModel(StandInModel.Rule.Longer) })
            .TranslateAsync(Path.Combine(Folder, "documents", name), "Testish", Output(StandInModel.Rule.Longer));
        Assert.Contains(result.Warnings, w => w.Contains(expected));
    }

    [Fact]
    public async Task Lines_before_the_start_of_the_PDF_are_skipped()
    {
        var (failure, _) = await Run(Path.Combine(Folder, "documents", "var-junk-before.pdf"), StandInModel.Rule.Unchanged);
        Assert.Null(failure);
        Assert.Equal(Words(Path.Combine(Folder, "documents", "chrome-article.pdf")), Words(Output(StandInModel.Rule.Unchanged)));
    }

    /// An error that nobody foresaw, from one of the libraries underneath, is explained instead of passed on as it is.
    [Fact]
    public async Task An_unexpected_error_of_a_library_is_explained()
    {
        var model = new StandInModel(StandInModel.Rule.Unchanged) { Refuses = _ => throw new InvalidOperationException("'PdfTrailer' must not be null here.") };
        var e = await Assert.ThrowsAsync<TranslationException>(() => new DocumentTranslator(new TranslateOptions { CustomProvider = model })
            .TranslateAsync(Path.Combine(Folder, "documents", "chrome-lists.pdf"), "Testish", Output(StandInModel.Rule.Unchanged)));
        Assert.Contains("could not be processed (InvalidOperationException: 'PdfTrailer' must not be null here.)", e.Message);
        Assert.IsType<InvalidOperationException>(e.InnerException);
    }
}
