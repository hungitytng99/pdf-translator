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
        // What the libraries for reading and writing PDF throw on a file they do not understand says nothing to the user as it is.
        catch (Exception e) when (e is not (TranslationException or OperationCanceledException or IOException or UnauthorizedAccessException or HttpRequestException or OutOfMemoryException))
        {
            throw new TranslationException($"This file could not be processed ({e.GetType().Name}: {e.Message}). Saving it again with another PDF program often repairs it.", e);
        }
        finally
        {
            Raster.Trim();
            progress.Finish();
            string csv = output + ".usage.csv";
            try { Usage.AppendCsv(csv); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { progress.Say($"Could not write {csv}: {e.Message}"); }
        }
    }

    static (SKPicture Sheet, ReviewList Notes, List<(string Source, string Result)> Set) Compose(PageWork p, byte[] blank)
    {
        var notes = new ReviewList();
        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(new SKRect(0, 0, p.Width, p.Height));
        if (p.Failed is not null)
        {
            notes.Add($"Page {p.Number} was not translated and is left as it was. {p.Failed}");
            return (recorder.EndRecording(), notes, []);
        }
        // Rendered again, which takes far less time and memory than keeping the pictures of all pages since they were read.
        using var clean = PageRenderer.Render(blank, p);
        p.Clean = new Raster(clean, clean.Width / p.Width);
        try
        {
            var composer = new PageComposer(p, canvas, notes);
            composer.Compose();
            return (recorder.EndRecording(), notes, composer.Set);
        }
        finally
        {
            p.Clean.Dispose();
            p.Clean = null!;
        }
    }

    async Task<TranslationResult> RunAsync(string input, string language, string output, Progress progress, CancellationToken ct)
    {
        if (!File.Exists(input)) throw new TranslationException($"File not found: {input}");
        if (Path.GetFullPath(input) == Path.GetFullPath(output)) throw new TranslationException("Output must not overwrite the input.");
        byte[] source = await SourceFile.ReadAsync(input, ct);
        var provider = options.CustomProvider ?? ModelProviders.Create(options); // before the work starts: a missing key is reported at once
        using var owned = options.CustomProvider is null ? provider as IDisposable : null;
        var cheap = options.CustomCheapProvider ?? (string.IsNullOrWhiteSpace(options.CheapModel) ? null : ModelProviders.CreateCheap(options));
        using var ownedCheap = options.CustomCheapProvider is null ? cheap as IDisposable : null;
        // A batch is sent once, with the requests of all pages. What the cheaper model decides comes after that.
        if (cheap is not null && options.Batch) throw new TranslationException("A cheaper model that goes first and a batch cannot be used together yet. Leave out --cheap-model or --batch.");
        if (options.Batch && provider is not IBatchProvider) throw new TranslationException($"There is no batch mode for {provider.Model} yet. Leave out --batch.");
        source = SourceFile.Unlock(source, options.PdfPassword ?? Environment.GetEnvironmentVariable("PDF_PASSWORD"));
        var review = new ReviewList();

        progress.Say($"{Path.GetFileName(input)} ({new FileInfo(input).Length / 1e6:0.0} MB) to {language}, {provider.Model}{(options.Batch ? ", batch at half the price" : "")}{(cheap is null ? "" : $", {cheap.Model} goes first")}");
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
        var model = new ModelTranslator(options, language, cache, Usage, provider, jobs, cheap);
        await jobs.ResumeAsync(ct);
        progress.Step("terms", options.AutoTerms ? "collecting recurring terms" : "recurring terms are switched off");
        var terms = new TermList(options.Glossary, progress);
        if (options.AutoTerms) await terms.CollectAsync(model, facts, output, ct);

        progress.Step("translating", $"translating {pages.Count} page(s), {progress.Cost}", pages.Count);
        var titles = options.Pages is null ? Bookmarks.TranslateAsync(model, source, ct) : Task.FromResult(new Dictionary<string, string>());
        var memory = string.IsNullOrWhiteSpace(options.Memory) ? null : new TranslationMemory(options.Memory, options, language, provider.Model, progress.Say);
        var translator = new PageTranslator(source, blank, facts, model, jobs, options.Batch, progress, memory);
        jobs.Expect(pages.Count);
        // A batch is sent when all pages have added their requests, so they all have to run at once.
        int parallel = Math.Max(1, options.Batch ? pages.Count : options.Parallelism);
        await Parallel.ForEachAsync(pages, new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct }, async (p, token) => await translator.TranslateAsync(p, token));
        await jobs.CleanUpAsync();
        if (memory is not null) progress.Say(memory.Summary);
        if (cheap is not null)
            progress.Say($"{cheap.Model} went first: {model.PicturesWithoutText} page picture(s) without text to translate, {model.DraftsKept} text translation(s) kept, {model.DraftsReplaced} done again by {provider.Model}");
        // A model that declines everything has translated nothing: that is a failure, not a document to review.
        if (pages.Count > 0 && pages.All(p => p.Failed is not null)) throw new TranslationException(pages[0].Failed!);

        progress.Step("writing", "setting the new text and writing the file", pages.Count);
        using var overlay = Compose(pages, blank, terms, review, progress);
        byte[] stripped = TextRemover.Remove(source, pages.ToDictionary(p => p.Number, p => p.Remove), pages, formulas: true);
        TextRemover.Check(stripped, pages, p => p.Letters.Where(l => !p.Remove.Contains(l.TextSequence)), review);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        DocumentWriter.Save(stripped, overlay, pages, await titles, output);

        foreach (var p in pages) foreach (string note in p.Notes) review.Add($"Page {p.Number}: {note}.");
        if (pages.Where(p => p.OldLayer).Select(p => p.Number).ToList() is { Count: > 0 } old)
            review.Add($"Page {string.Join(", ", old)}: the text layer that is never drawn (of a scan, for search and copy) is still in the old language.");
        terms.Report(review);
        await review.SaveAsync(output, ct);
        return new(output, review.Items, Usage);
    }

    /// The new text layer is one PDF with a page per translated page, so fonts are embedded once.
    static MemoryStream Compose(List<PageWork> pages, byte[] blank, TermList terms, ReviewList review, Progress progress)
    {
        var overlay = new MemoryStream();
        using var doc = SKDocument.CreatePdf(overlay);
        // Pages are set side by side, each on a sheet of its own. The sheets go into the document in the order of the pages,
        // and so do the notes for the review: the result does not depend on which page is ready first.
        int together = Math.Clamp(Environment.ProcessorCount, 1, 8);
        for (int from = 0; from < pages.Count; from += 2 * together)
        {
            var sheets = new (SKPicture Sheet, ReviewList Notes, List<(string Source, string Result)> Set)[Math.Min(2 * together, pages.Count - from)];
            try
            {
                Parallel.For(0, sheets.Length, new ParallelOptions { MaxDegreeOfParallelism = together }, i =>
                {
                    sheets[i] = Compose(pages[from + i], blank);
                    progress.Quiet();
                });
            }
            catch (AggregateException e) when (e.InnerException is not null)
            {
                foreach (var s in sheets) s.Sheet?.Dispose();
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            }
            for (int i = 0; i < sheets.Length; i++)
            {
                var p = pages[from + i];
                using var sheet = sheets[i].Sheet;
                doc.BeginPage(p.Width, p.Height).DrawPicture(sheet);
                doc.EndPage();
                foreach (string note in sheets[i].Notes.Items) review.Add(note);
                foreach (var (source, result) in sheets[i].Set) terms.Check(p.Number, source, result);
            }
        }
        doc.Close();
        return overlay;
    }
}
