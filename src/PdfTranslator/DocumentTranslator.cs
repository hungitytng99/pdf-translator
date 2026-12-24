using SkiaSharp;

namespace PdfTranslator;

/// <summary>
/// File + language in, translated PDF out. For each page:
/// 1. read the text layer, 2. render the page without its text, 3. ask the model to translate the text layer and,
/// where there are pictures, the text inside them, 4. remove the old text, 5. set the new text in the same place.
/// This class only runs the steps. Pages/ reads, Translation/ asks the model, Writing/ makes the new file.
/// </summary>
public sealed class DocumentTranslator(TranslateOptions options)
{
    /// <summary>Tokens and cost of the last run. Also filled when TranslateAsync throws: finished calls are billed anyway.</summary>
    public UsageReport Usage { get; private set; } = new();

    public async Task<TranslationResult> TranslateAsync(string input, string language, string output, CancellationToken ct = default)
    {
        Usage = new();
        var progress = new Progress(options.Log, Usage);
        try { return await RunAsync(input, language, output, progress, ct); }
        finally
        {
            progress.Finish();
            string csv = output + ".usage.csv";
            try { Usage.AppendCsv(csv); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { progress.Say($"Could not write {csv}: {e.Message}"); }
        }
    }

    async Task<TranslationResult> RunAsync(string input, string language, string output, Progress progress, CancellationToken ct)
    {
        if (!File.Exists(input)) throw new TranslationException($"File not found: {input}");
        if (Path.GetFullPath(input) == Path.GetFullPath(output)) throw new TranslationException("Output must not overwrite the input.");
        byte[] source = await SourceFile.ReadAsync(input, ct);
        var provider = options.CustomProvider ?? ModelProviders.Create(options); // before the work starts: a missing key is reported at once
        using var owned = options.CustomProvider is null ? provider as IDisposable : null;
        if (options.Batch && provider is not IBatchProvider) throw new TranslationException($"There is no batch mode for {provider.Model} yet. Leave out --batch.");
        source = SourceFile.Unlock(source, options.PdfPassword ?? Environment.GetEnvironmentVariable("PDF_PASSWORD"));
        var review = new ReviewList();

        progress.Say($"{Path.GetFileName(input)} ({new FileInfo(input).Length / 1e6:0.0} MB) to {language}, {provider.Model}{(options.Batch ? ", batch at half the price" : "")}");
        progress.Step("reading", "reading the file");
        var pages = PageReader.Read(source, options);
        progress.Say($"{pages.Count} page(s) to translate");
        var facts = DocumentFacts.Read(source);
        foreach (var p in pages) (p.Logos, p.Before, p.After) = (facts.Logos, facts.Before.GetValueOrDefault(p.Number, ""), facts.After.GetValueOrDefault(p.Number, ""));
        HiddenTextFinder.Mark(source, pages, options.Ocr == OcrMode.Auto, ct);
        byte[] blank = TextRemover.Remove(source, pages.ToDictionary(p => p.Number, p => p.Letters.Select(l => l.TextSequence).Except(p.Unreadable).ToHashSet()), pages);
        TextRemover.Check(blank, pages, p => p.Letters.Where(l => p.Unreadable.Contains(l.TextSequence)), review);

        string cache = Path.GetFullPath(output) + ".cache";
        var jobs = new BatchJobs(provider as IBatchProvider, options.Batch, cache, options.BatchPollSeconds, progress.Say);
        var model = new ModelTranslator(options, language, cache, Usage, provider, jobs);
        await jobs.ResumeAsync(ct);
        progress.Step("terms", options.AutoTerms ? "collecting recurring terms" : "recurring terms are switched off");
        var terms = new TermList(options.Glossary, progress);
        if (options.AutoTerms) await terms.CollectAsync(model, facts, output, ct);

        progress.Step("translating", $"translating {pages.Count} page(s), {progress.Cost}", pages.Count);
        var titles = options.Pages is null ? Bookmarks.TranslateAsync(model, source, ct) : Task.FromResult(new Dictionary<string, string>());
        var translator = new PageTranslator(source, blank, facts, model, jobs, options.Batch, progress);
        jobs.Expect(pages.Count);
        // A batch is sent when all pages have added their requests, so they all have to run at once.
        int parallel = Math.Max(1, options.Batch ? pages.Count : options.Parallelism);
        await Parallel.ForEachAsync(pages, new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct }, async (p, token) => await translator.TranslateAsync(p, token));
        await jobs.CleanUpAsync();

        progress.Step("writing", "setting the new text and writing the file", pages.Count);
        using var overlay = Compose(pages, terms, review, progress);
        byte[] stripped = TextRemover.Remove(source, pages.ToDictionary(p => p.Number, p => p.Remove), pages, formulas: true);
        TextRemover.Check(stripped, pages, p => p.Letters.Where(l => !p.Remove.Contains(l.TextSequence)), review);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        DocumentWriter.Save(stripped, overlay, pages, await titles, output);

        terms.Report(review);
        await review.SaveAsync(output, ct);
        return new(output, review.Items, Usage);
    }

    /// The new text layer is one PDF with a page per translated page, so fonts are embedded once.
    static MemoryStream Compose(List<PageWork> pages, TermList terms, ReviewList review, Progress progress)
    {
        var overlay = new MemoryStream();
        using var doc = SKDocument.CreatePdf(overlay);
        foreach (var p in pages)
        {
            new PageComposer(p, doc.BeginPage(p.Width, p.Height), terms, review).Compose();
            doc.EndPage();
            progress.Quiet();
        }
        doc.Close();
        return overlay;
    }
}
