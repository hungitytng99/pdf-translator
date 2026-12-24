using System.Text;
using System.Text.RegularExpressions;
using PDFtoImage;
using PdfSharp.Drawing;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace PdfTranslator;

public enum OcrMode { Auto, Always, Never }
public sealed class TranslationException(string message, Exception? inner = null) : Exception(message, inner);
public sealed record TranslationResult(string OutputPath, IReadOnlyList<string> Warnings, UsageReport Usage);

public sealed class TranslateOptions
{
    /// "claude", "openai", "gemini", "compatible" or a name added with ModelProviders.Register. Default: the one the model belongs to, else Claude.
    public string? Provider { get; set; }
    /// Default: the provider's default model.
    public string? Model { get; set; }
    /// Address of the API, for "compatible" and for proxies.
    public string? BaseUrl { get; set; }
    /// Your own provider. Takes the place of Provider, Model, BaseUrl and ApiKey.
    public IModelProvider? CustomProvider { get; set; }
    /// Default: the environment variable of the provider, like ANTHROPIC_API_KEY. Load it from a secret store, never from source code.
    public string? ApiKey { get; set; }
    /// Claude only. Default: ANTHROPIC_WORKSPACE_ID (wrkspc_...).
    public string? WorkspaceId { get; set; }
    public string? SourceLanguage { get; set; }
    public string? Glossary { get; set; }
    /// Ask the model for the recurring terms of the whole document first, so that all pages use the same words.
    public bool AutoTerms { get; set; } = true;
    public OcrMode Ocr { get; set; } = OcrMode.Auto;
    public HashSet<int>? Pages { get; set; }
    /// Calls to the model at the same time.
    public int Parallelism { get; set; } = 12;
    /// Half the price. The result takes up to an hour, in rare cases a day. Only for providers that have it: Claude.
    public bool Batch { get; set; }
    public int BatchPollSeconds { get; set; } = 20;
    /// Owner (permission) password of a protected PDF. Default: PDF_PASSWORD. The translated file is saved without protection.
    public string? PdfPassword { get; set; }
    public Action<string>? Log { get; set; }
}

/// <summary>
/// File + language in, translated PDF out. For each page:
/// 1. read the text layer, 2. render the page without its text, 3. ask the model to translate the text layer and,
/// where there are pictures, the text inside them, 4. remove the old text, 5. set the new text in the same place.
/// </summary>
public sealed class DocumentTranslator(TranslateOptions options)
{
    sealed class PageWork
    {
        public required int Number;
        public required float Width, Height;
        public required List<Letter> Letters;
        public required bool ReadImages;
        public HashSet<int> Hidden = [], Invisible = []; // mostly covered; not one letter visible
        public List<SKRect> Logos = [];
        public List<Line> Lines = [];
        public HashSet<int> Cut = []; // lines that are not offered for translation
        public List<TextStyle> Styles = [];
        public Raster Clean = null!;
        public TextReply Text = new([]);
        public ImageReply Images = new([]);
        public HashSet<int> Remove = [];
        public HashSet<int> Unreadable = []; // letters without a character code: their picture is read instead
        public required PageFrame Frame;
        public List<PageLink> Links = [];
        public string Before = "", After = ""; // text of the neighbouring pages when a sentence runs across
        public readonly TextLayout.Marks Marks = new();
    }

    /// <param name="Annotation">position in the page's list of annotations</param><param name="Id">the same for the pieces of one link over several lines</param>
    sealed record PageLink(int Annotation, SKRect Box, int Id);

    /// Converts between the page as displayed (points from the top left) and the coordinates inside the file.
    readonly record struct PageFrame(double X, double Y, double Width, double Height, int Rotate)
    {
        public static PageFrame Of(PdfSharp.Pdf.PdfPage page)
        {
            var box = page.Elements.ContainsKey("/CropBox") ? page.CropBox : page.MediaBox;
            return new(box.X1, box.Y1, box.Width, box.Height, ((page.Rotate % 360) + 360) % 360);
        }
        public (double X, double Y) ToFile(double x, double y) => Rotate switch
        {
            90 => (X + y, Y + x), 180 => (X + Width - x, Y + y), 270 => (X + Width - y, Y + Height - x), _ => (X + x, Y + Height - y),
        };
        public (double X, double Y) ToPage(double x, double y) => Rotate switch
        {
            90 => (y - Y, x - X), 180 => (X + Width - x, y - Y), 270 => (Y + Height - y, X + Width - x), _ => (x - X, Y + Height - y),
        };
        public PdfSharp.Pdf.PdfRectangle ToFile(SKRect r)
        {
            var (a, b) = (ToFile(r.Left, r.Top), ToFile(r.Right, r.Bottom));
            return new(new XPoint(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y)), new XPoint(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)));
        }
        public SKRect ToPage(PdfSharp.Pdf.PdfRectangle r)
        {
            var (a, b) = (ToPage(r.X1, r.Y1), ToPage(r.X2, r.Y2));
            return new((float)Math.Min(a.X, b.X), (float)Math.Min(a.Y, b.Y), (float)Math.Max(a.X, b.X), (float)Math.Max(a.Y, b.Y));
        }
    }
    sealed record Placed(List<Run> Runs, SKRect Box, float Angle, string Align, int LineCount, float Leading, string Source, Raster.Underline? Underline = null, bool Justify = false, float Hang = 0)
    {
        public bool Middle => Align == "center";
        /// Where it stands on the page. Text at an odd angle, like a watermark, does not take up room.
        public SKRect? OnPage => Turned(Box, Angle);
    }

    /// What repeats through the file, seen from all pages, also those that are not translated.
    sealed class DocumentFacts
    {
        public required List<string> Texts;
        public required List<(string Text, SKRect Box)> Furniture; // headers and footers
        public required List<SKRect> Logos;
        public required Dictionary<int, string> Before, After;
    }

    static SKRect? Turned(SKRect box, float angle) => angle == 0 ? box : angle % 90 == 0 ? SKMatrix.CreateRotationDegrees(angle).MapRect(box) : null;

    readonly List<string> _warnings = [];
    static readonly object PdfiumLock = new(); // PDFium is not thread safe

    /// <summary>Tokens and cost of the last run. Also filled when TranslateAsync throws: finished calls are billed anyway.</summary>
    public UsageReport Usage { get; private set; } = new();
    Progress _progress = new(null, new());

    public async Task<TranslationResult> TranslateAsync(string input, string language, string output, CancellationToken ct = default)
    {
        Usage = new();
        _progress = new(options.Log, Usage);
        try { return await RunAsync(input, language, output, ct); }
        finally
        {
            _progress.Finish();
            string csv = output + ".usage.csv";
            try { Usage.AppendCsv(csv); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _progress.Say($"Could not write {csv}: {e.Message}"); }
        }
    }

    async Task<TranslationResult> RunAsync(string input, string language, string output, CancellationToken ct)
    {
        if (!File.Exists(input)) throw new TranslationException($"File not found: {input}");
        if (Path.GetFullPath(input) == Path.GetFullPath(output)) throw new TranslationException("Output must not overwrite the input.");
        byte[] source = Path.GetExtension(input).ToLowerInvariant() switch
        {
            ".pdf" => await File.ReadAllBytesAsync(input, ct),
            ".png" or ".jpg" or ".jpeg" or ".webp" => ImageToPdf(input),
            var ext => throw new TranslationException($"Unsupported file type '{ext}'. Supported: pdf, png, jpg, webp."),
        };
        var provider = options.CustomProvider ?? ModelProviders.Create(options); // before the work starts: a missing key is reported at once
        using var owned = options.CustomProvider is null ? provider as IDisposable : null;
        if (options.Batch && provider is not IBatchProvider) throw new TranslationException($"There is no batch mode for {provider.Model} yet. Leave out --batch.");
        _warnings.Clear(); _offTerms.Clear(); _terms = [];
        source = Unlock(source, options.PdfPassword ?? Environment.GetEnvironmentVariable("PDF_PASSWORD"));

        _progress.Say($"{Path.GetFileName(input)} ({new FileInfo(input).Length / 1e6:0.0} MB) to {language}, {provider.Model}{(options.Batch ? ", batch at half the price" : "")}");
        _progress.Step("reading", "reading the file");
        var pages = ReadPages(source);
        _progress.Say($"{pages.Count} page(s) to translate");
        var facts = ReadFacts(source);
        foreach (var p in pages) (p.Logos, p.Before, p.After) = (facts.Logos, facts.Before.GetValueOrDefault(p.Number, ""), facts.After.GetValueOrDefault(p.Number, ""));
        FindHiddenText(source, pages, ct);
        byte[] blank = Strip(source, pages.ToDictionary(p => p.Number, p => p.Letters.Select(l => l.TextSequence).Except(p.Unreadable).ToHashSet()), pages);
        CheckStripped(blank, pages, p => p.Letters.Where(l => p.Unreadable.Contains(l.TextSequence)));

        string cache = Path.GetFullPath(output) + ".cache";
        var jobs = new BatchJobs(provider as IBatchProvider, options.Batch, cache, options.BatchPollSeconds, _progress.Say);
        var model = new ModelTranslator(options, language, cache, Usage, provider, jobs);
        await jobs.ResumeAsync(ct);
        _progress.Step("terms", options.AutoTerms ? "collecting recurring terms" : "recurring terms are switched off");
        await FixTermsAsync(model, facts, output, ct);
        _progress.Step("translating", $"translating {pages.Count} page(s), {_progress.Cost}", pages.Count);
        var titles = options.Pages is null ? TranslateTitlesAsync(model, source, ct) : Task.FromResult(new Dictionary<string, string>());
        jobs.Expect(pages.Count);
        await Parallel.ForEachAsync(pages, new ParallelOptions { MaxDegreeOfParallelism = options.Batch ? Math.Max(1, pages.Count) : Math.Max(1, options.Parallelism), CancellationToken = ct }, async (p, token) =>
        {
            using var picture = Render(source, p);
            using var original = Smaller(picture);
            var clean = Render(blank, p);
            p.Clean = new Raster(clean, clean.Width / p.Width);
            // Hidden text is the OCR layer of a scan: the picture itself is read instead.
            p.Lines = PageText.Lines(p.Letters.Where(l => !p.Hidden.Contains(l.TextSequence) && !p.Unreadable.Contains(l.TextSequence)), p.Height, p.Clean.HasRule,
                p.Clean.Underlines, p.Links.Select(l => (l.Box, l.Id)).ToList(), p.Clean.HasBorder);
            MatchColors(p, new Raster(picture, p.Clean.Scale));
            // A footer partly covered by a drawing: translating the piece that sticks out would leave two languages in one line.
            p.Cut = Enumerable.Range(0, p.Lines.Count).Where(i => p.Lines[i] is var l && facts.Furniture.Any(f => f.Text.Length > l.Text.Length && f.Text.Contains(l.Text) && f.Box.Contains(l.Box.MidX, l.Box.MidY))
                // A formula on its own line stays where it is.
                || p.Lines[i].Formulas.Any() && !p.Lines[i].Runs.Any(r => r.Math is null && r.Text.Any(char.IsLetter))).ToHashSet();

            var text = p.Lines.Where((_, i) => !p.Cut.Contains(i)).Any(l => l.Text.Any(char.IsLetter))
                ? TranslateLinesAsync(model, p, original, token) : Task.FromResult(p.Text);
            var images = p.ReadImages ? ReadPicturesAsync(model, p, token) : Task.FromResult(p.Images);
            await jobs.PageReadyAsync(token);
            await Task.WhenAll(text, images);
            (p.Text, p.Images) = (await text, await images);
            _progress.Page($"page {p.Number}: {p.Text.Blocks.Count(b => b.Text.Length > 0)} text blocks, {p.Images.Items.Length} image texts", !options.Batch);
        });
        await jobs.CleanUpAsync();
        _progress.Step("writing", "setting the new text and writing the file", pages.Count);

        // The new text layer is one PDF with a page per translated page, so fonts are embedded once.
        using var overlay = new MemoryStream();
        using (var doc = SKDocument.CreatePdf(overlay))
        {
            foreach (var p in pages)
            {
                Compose(p, doc.BeginPage(p.Width, p.Height));
                doc.EndPage();
                _progress.Quiet();
            }
            doc.Close();
        }

        byte[] stripped = Strip(source, pages.ToDictionary(p => p.Number, p => p.Remove), pages, formulas: true);
        CheckStripped(stripped, pages, p => p.Letters.Where(l => !p.Remove.Contains(l.TextSequence)));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        Merge(stripped, overlay, pages, await titles, output);

        foreach (var (term, where) in _offTerms.OrderByDescending(t => t.Value.Count))
            _warnings.Add($"Term \"{term.Source}\" is not always \"{term.Target}\": page {string.Join(", ", where)}.");

        string review = output + ".review.txt";
        if (_warnings.Count > 0) await File.WriteAllLinesAsync(review, _warnings, ct);
        else File.Delete(review);
        return new(output, _warnings, Usage);
    }

    static async Task<TextReply> TranslateLinesAsync(ModelTranslator model, PageWork p, SKBitmap original, CancellationToken ct)
    {
        string[] described = DescribeLines(p);
        var ids = Enumerable.Range(0, p.Lines.Count).Where(i => !p.Cut.Contains(i)).ToList();
        var parts = PageParts.Split(p.Lines, ids, p.Clean);
        var (first, repeats) = PageParts.FindRepeats(p.Lines, parts);
        Task<TextReply> Ask(IEnumerable<int> lines, string part, bool batch) =>
            model.TranslateTextAsync(p.Number, string.Join('\n', lines.Select(i => described[i])), original, p.Before, p.After, part, batch, ct);

        var replies = await Task.WhenAll(first.Select((part, n) => Ask(part, parts.Count == 1 ? "" : $"-{n + 1}", true)).ToList());
        var blocks = replies.SelectMany(r => r.Blocks).ToList();
        foreach (var part in repeats) blocks.AddRange(PageParts.Reuse(p.Lines, blocks.ToList(), part));

        // What a repeated form has on its own, and lines a long reply skipped.
        for (int round = 0; round < 2; round++)
        {
            var answered = blocks.SelectMany(b => b.Lines).ToHashSet();
            var missing = ids.Where(i => !answered.Contains(i) && p.Lines[i].Text.Any(char.IsLetter)).ToList();
            if (missing.Count == 0) break;
            // A lone bracket or colon belongs to the words next to it.
            missing = ids.Where(i => !answered.Contains(i) && (missing.Contains(i) || repeats.Any(part => part.Contains(i)))).ToList();
            blocks.AddRange((await Ask(missing, round == 0 ? "-rest" : "-rest2", false)).Blocks);
        }
        return new([.. JoinCells(p, blocks)]);
    }

    /// A translated title and an unchanged code below it, like "Invoice" and "(A4)", are one cell. Left apart, the taller new text would run into the kept line.
    static List<TextBlockResult> JoinCells(PageWork p, List<TextBlockResult> blocks)
    {
        var valid = blocks.Where(b => b.Lines.Length > 0 && b.Lines.All(i => i >= 0 && i < p.Lines.Count && p.Lines[i].Angle == 0)).ToList();
        var kept = valid.Where(b => string.IsNullOrWhiteSpace(b.Text) && b.Lines.Length == 1 && p.Lines[b.Lines[0]].Text.Any(char.IsLetter)).ToList();
        foreach (var below in kept)
        {
            var line = p.Lines[below.Lines[0]];
            bool SameCell(TextBlockResult b)
            {
                var above = p.Lines[b.Lines[^1]].Box;
                float height = Math.Min(above.Height, line.Box.Height), gap = line.Box.Top - above.Bottom;
                return b.Lines.Length <= 2 && gap > -0.5f * height && gap < 0.35f * height && Math.Abs(above.MidX - line.Box.MidX) < height
                    && Math.Max(above.Height, line.Box.Height) < 1.6f * height
                    && !p.Clean.HasRule(new(Math.Min(above.Left, line.Box.Left), above.MidY, Math.Max(above.Right, line.Box.Right), line.Box.MidY), false);
            }
            int at = blocks.FindIndex(b => !string.IsNullOrWhiteSpace(b.Text) && valid.Contains(b) && SameCell(b));
            if (at < 0) continue;
            var block = blocks[at];
            string text = LooksLike(line.Dominant, p.Lines[block.Lines[0]].Dominant) ? line.Text : $"<s{p.Styles.IndexOf(line.Dominant)}>{line.Text}</s{p.Styles.IndexOf(line.Dominant)}>";
            blocks[at] = new([.. block.Lines, .. below.Lines], "center", $"{block.Text}\n{text}");
            valid.Add(blocks[at]);
            blocks.Remove(below);
        }

        // The same label twice, side by side, on two lines each: the second lines can be mixed up. Each belongs under its own first line.
        for (int i = 0; i < blocks.Count; i++)
            for (int j = i + 1; j < blocks.Count; j++)
            {
                TextBlockResult a = blocks[i], b = blocks[j];
                if (a.Text != b.Text || a.Lines.Length != b.Lines.Length || a.Lines.Length < 2 || !valid.Contains(a) || !valid.Contains(b)) continue;
                float Apart(int x, int y) => Math.Abs(p.Lines[x].Box.MidX - p.Lines[y].Box.MidX);
                float Width(int[] l) => l.Sum(x => Apart(l[0], x));
                int[] first = [a.Lines[0], .. b.Lines[1..]], second = [b.Lines[0], .. a.Lines[1..]];
                if (Width(first) + Width(second) < 0.5f * (Width(a.Lines) + Width(b.Lines)))
                {
                    valid.Remove(a); valid.Remove(b);
                    (blocks[i], blocks[j]) = (a with { Lines = first }, b with { Lines = second });
                    valid.Add(blocks[i]); valid.Add(blocks[j]);
                }
            }

        // "informa-tion", copied from a narrow cell: whole again if the page also has the word in one piece.
        var words = blocks.SelectMany(b => Regex.Matches(b.Text, @"\p{L}+").Select(m => m.Value.ToLowerInvariant())).ToHashSet();
        return blocks.Select(b => b with { Text = Regex.Replace(b.Text, @"(?<![\p{L}-])(\p{L}{2,})-(\p{Ll}{2,})(?![\p{L}-])",
            m => words.Contains((m.Groups[1].Value + m.Groups[2].Value).ToLowerInvariant()) ? m.Groups[1].Value + m.Groups[2].Value : m.Value) }).ToList();
    }

    static async Task<ImageReply> ReadPicturesAsync(ModelTranslator model, PageWork p, CancellationToken ct)
    {
        var strips = PageParts.Strips(p.Clean);
        if (strips.Count == 1) return await model.TranslateImageAsync(p.Number, p.Clean.Bitmap, 0, "", ct);
        var replies = await Task.WhenAll(strips.Select((s, n) =>
        {
            using var strip = new SKBitmap(p.Clean.Bitmap.Width, s.Bottom - s.Top, p.Clean.Bitmap.ColorType, p.Clean.Bitmap.AlphaType);
            using (var canvas = new SKCanvas(strip)) canvas.DrawBitmap(p.Clean.Bitmap, 0, -s.Top, new SKSamplingOptions(SKFilterMode.Nearest));
            return model.TranslateImageAsync(p.Number, strip, s.Top, $"-{n + 1}", ct); // encodes the picture before it returns
        }).ToList());
        return new(replies.SelectMany(r => r.Items).ToArray());
    }

    /// For the text layer the picture only shows what belongs together. The words themselves are sent as text.
    static SKBitmap Smaller(SKBitmap page)
    {
        return page.Resize(new SKImageInfo(page.Width * 11 / 20, page.Height * 11 / 20), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
    }

    static DocumentFacts ReadFacts(byte[] source)
    {
        using var pdf = PdfDocument.Open(source);
        var lines = new List<(string Text, SKRect Box)>();
        var pictures = new List<SKRect>();
        var bodies = new List<(int Page, float Width, List<Line> Lines)>();
        foreach (var page in pdf.GetPages())
        {
            var found = PageText.Lines(page.Letters, (float)page.Height, (_, _) => false);
            lines.AddRange(found.Select(l => (l.Text, l.Box)));
            bodies.Add((page.Number, (float)page.Width, found.Where(l => l.Angle == 0 && l.Text.Count(char.IsLetter) >= 25).ToList()));
            pictures.AddRange(page.GetImages().Select(i => i.BoundingBox).Where(b => b.Width * b.Height < 0.05 * page.Width * page.Height)
                .Select(b => new SKRect((float)b.Left, (float)(page.Height - b.Top), (float)b.Right, (float)(page.Height - b.Bottom))).Distinct());
        }
        static (int, int, int, int) Place(SKRect r) => ((int)MathF.Round(r.Left / 3), (int)MathF.Round(r.Top / 3), (int)MathF.Round(r.Right / 3), (int)MathF.Round(r.Bottom / 3));
        // A sentence that runs over the page break: each page then gets a glimpse of the other one.
        var repeated = lines.GroupBy(l => (l.Text, Place(l.Box))).Where(g => g.Count() >= 3).Select(g => g.Key.Text).ToHashSet();
        Dictionary<int, string> before = [], after = [];
        foreach (var (one, two) in bodies.Zip(bodies.Skip(1)))
        {
            List<Line> Column(List<Line> all, float width, bool right) =>
                all.Where(l => !repeated.Contains(l.Text)).ToList() is var body && body.Where(l => l.Box.Left > width / 2 == right).ToList() is { Count: >= 5 } half ? half : body;
            var end = Column(one.Lines, one.Width, true).OrderByDescending(l => l.Box.Bottom).Take(2).Reverse().ToList();
            var start = Column(two.Lines, two.Width, false).OrderBy(l => l.Box.Top).Take(2).ToList();
            foreach (var pair in new[] { end, start }) // a second line only when it belongs to the same paragraph
                if (pair.Count == 2 && pair[1].Box.Top - pair[0].Box.Bottom > 0.8f * pair[0].Box.Height) pair.RemoveAt(pair == end ? 0 : 1);
            if (end.Count == 0 || start.Count == 0 || ".!?:;。！？：；…".Contains(end[^1].Text.TrimEnd('"', '”', '»', ')', ' ').LastOrDefault('.')) || !(start[0].Text[0] is var c && char.IsLetter(c) && !char.IsUpper(c))) continue;
            before[two.Page] = "… " + string.Join(' ', end.Select(l => l.Text));
            after[one.Page] = string.Join(' ', start.Select(l => l.Text)) + " …";
        }
        return new()
        {
            Before = before, After = after,
            Texts = lines.Select(l => l.Text).ToList(),
            Furniture = lines.GroupBy(l => (l.Text, Place(l.Box))).Where(g => g.Count() >= 3).Select(g => g.First()).ToList(),
            Logos = pictures.GroupBy(Place).Where(g => g.Count() >= 3).Select(g => g.First()).ToList(),
        };
    }

    static string Plain(string s) => Regex.Replace(s.Normalize(NormalizationForm.FormKC), @"\s+", " ").Trim().ToLowerInvariant();

    async Task FixTermsAsync(ModelTranslator model, DocumentFacts facts, string output, CancellationToken ct)
    {
        var distinct = facts.Texts.Where(t => t.Count(char.IsLetter) > 1).Distinct().ToList();
        if (!options.AutoTerms || distinct.Count < 30) return; // a page or two stay consistent without it
        var text = new StringBuilder();
        foreach (string line in distinct)
            if (text.Length < 200_000) text.AppendLine(line);
        var taken = (options.Glossary ?? "").Split('\n').Select(l => Plain(l.Split('=')[0])).ToHashSet();
        // Dense pages are translated in parts, so a cell that says "None" twenty times needs one answer before that.
        var labels = facts.Texts.Select(t => t.Trim()).Where(t => t.Length is > 1 and <= 30 && t.Any(char.IsLetter)).GroupBy(t => t)
            .Where(g => g.Count() >= 3).OrderByDescending(g => g.Count()).Take(80).Select(g => g.Key).ToHashSet();
        var reply = await model.CollectTermsAsync(text.ToString(), string.Join('\n', labels), ct);
        model.Labels = (reply.Labels ?? []).Where(t => labels.Contains(t.Source) && !taken.Contains(Plain(t.Source)) && t.Target.Trim().Length is > 0 and <= 60 && !t.Target.Contains('\n'))
            .DistinctBy(t => t.Source).ToList();

        // Only terms that really recur, once each. The user's own glossary wins.
        string all = string.Join('\n', facts.Texts.Select(Plain));
        model.Terms = reply.Terms.Where(t => t.Source.Length is > 1 and <= 60 && t.Target.Trim().Length is > 0 and <= 80 && !(t.Source + t.Target).Contains('\n')
            && Regex.Count(all, Regex.Escape(Plain(t.Source))) >= 2 && taken.Add(Plain(t.Source))).Take(80).ToList();
        _terms = model.Terms;
        if (_terms.Count == 0) return;
        string file = output + ".glossary.txt";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        await File.WriteAllLinesAsync(file, _terms.Select(t => $"{t.Source} = {t.Target}"), ct);
        _progress.Say($"{_terms.Count} recurring terms: {file}");
    }

    IReadOnlyList<Term> _terms = [];
    readonly Dictionary<Term, SortedSet<int>> _offTerms = [];

    List<PageWork> ReadPages(byte[] source)
    {
        using var pdf = PdfDocument.Open(source);
        using var file = PdfReader.Open(new MemoryStream(source), PdfDocumentOpenMode.Modify);
        return pdf.GetPages().Where(p => options.Pages?.Contains(p.Number) ?? true).Select(p =>
        {
            var letters = p.Letters.ToList();
            double area = p.Width * p.Height;
            // Small pictures are nearly always icons and logos.
            bool pictures = p.GetImages().Any(i => i.BoundingBox.Width * i.BoundingBox.Height > 0.03 * area);
            var unreadable = options.Ocr == OcrMode.Never ? [] : PageText.Unreadable(letters);
            var frame = PageFrame.Of(file.Pages[p.Number - 1]);
            return new PageWork
            {
                Frame = frame, Links = ReadLinks(file.Pages[p.Number - 1], frame), Unreadable = unreadable,
                Number = p.Number, Width = (float)p.Width, Height = (float)p.Height, Letters = letters,
                ReadImages = options.Ocr == OcrMode.Always || options.Ocr == OcrMode.Auto && (pictures || unreadable.Count > 0 || letters.Count(PageText.IsVisible) < 10),
            };
        }).ToList();
    }

    static List<PageLink> ReadLinks(PdfSharp.Pdf.PdfPage page, PageFrame frame)
    {
        var links = new List<PageLink>();
        string last = "";
        var annotations = page.Elements.GetArray("/Annots");
        for (int i = 0; i < (annotations?.Elements.Count ?? 0); i++)
        {
            if (annotations!.Elements.GetDictionary(i) is not { } a || a.Elements.GetName("/Subtype") != "/Link") continue;
            var action = a.Elements.GetDictionary("/A");
            string target = action?.Elements.GetString("/URI") is { Length: > 0 } uri ? uri : (action?.Elements.GetValue("/D") ?? a.Elements.GetValue("/Dest"))?.ToString() ?? $"#{i}";
            links.Add(new(i, frame.ToPage(a.Elements.GetRectangle("/Rect")), links.Count > 0 && target == last ? links[^1].Id : i + 1));
            last = target;
        }
        return links;
    }

    /// A PDF can forbid changes. Only its owner password lifts that.
    static byte[] Unlock(byte[] source, string? password)
    {
        bool locked;
        try { using var pdf = PdfDocument.Open(source); locked = pdf.IsEncrypted; }
        catch (UglyToad.PdfPig.Exceptions.PdfDocumentEncryptedException) { locked = true; }
        catch (UglyToad.PdfPig.Core.PdfDocumentFormatException e) { throw new TranslationException($"This file is damaged or not a PDF: {e.Message}"); }
        if (!locked) return source;
        try
        {
            using var doc = string.IsNullOrEmpty(password) ? PdfReader.Open(new MemoryStream(source), PdfDocumentOpenMode.Modify)
                : PdfReader.Open(new MemoryStream(source), password, PdfDocumentOpenMode.Modify);
            doc.SecurityHandler.SetEncryptionToNoneAndResetPasswords();
            using var open = new MemoryStream();
            doc.Save(open, false);
            return open.ToArray();
        }
        catch (PdfReaderException)
        {
            throw new TranslationException(string.IsNullOrEmpty(password)
                ? "This PDF is protected against changes. Set PDF_PASSWORD to its owner (permission) password, or ask its author for an unprotected copy."
                : "PDF_PASSWORD is not the owner (permission) password of this PDF.");
        }
    }

    static IEnumerable<PdfSharp.Pdf.PdfDictionary> Bookmarks(PdfSharp.Pdf.PdfDocument doc)
    {
        var seen = new HashSet<PdfSharp.Pdf.PdfDictionary>();
        var open = new Stack<PdfSharp.Pdf.PdfDictionary?>([doc.Internals.Catalog.Elements.GetDictionary("/Outlines")?.Elements.GetDictionary("/First")]);
        while (open.TryPop(out var item))
        {
            if (item is null || !seen.Add(item)) continue;
            open.Push(item.Elements.GetDictionary("/Next"));
            open.Push(item.Elements.GetDictionary("/First"));
            yield return item;
        }
    }

    static async Task<Dictionary<string, string>> TranslateTitlesAsync(ModelTranslator model, byte[] source, CancellationToken ct)
    {
        List<string> titles;
        using (var doc = PdfReader.Open(new MemoryStream(source), PdfDocumentOpenMode.Modify))
            titles = Bookmarks(doc).Select(b => b.Elements.GetString("/Title")).Prepend(doc.Info.Title).Where(t => t.Any(char.IsLetter)).Distinct().ToList();
        // A lone document title is mostly a file name.
        if (titles.Count < 2) return [];
        return (await model.TranslateTitlesAsync(titles, ct)).Titles.Where(t => t.I >= 0 && t.I < titles.Count && !string.IsNullOrWhiteSpace(t.T))
            .DistinctBy(t => t.I).ToDictionary(t => titles[t.I], t => t.T.Replace("\u200B", ""));
    }

    /// The file gives a colour before transparency is applied, and none for patterns. The page shows the real one.
    static void MatchColors(PageWork p, Raster original)
    {
        // The strokes of small print never reach their full colour in the picture.
        foreach (var line in p.Lines.Where(l => l.Angle == 0 && l.Dominant.Size * original.Scale >= 22))
        {
            var color = line.Runs[0].Style.Color;
            if (line.Runs.Any(r => r.Style.Color != color) || p.Clean.TextColor(original, line.Box) is not { } seen || Raster.Distance(seen, color) < 60) continue;
            line.Runs = line.Runs.Select(r => r with { Style = r.Style with { Color = seen } }).ToList();
        }
    }

    void FindHiddenText(byte[] source, List<PageWork> pages, CancellationToken ct)
    {
        var rounds = pages.ToDictionary(p => p, p => HiddenText.Rounds(p.Letters, p.Height));
        var stripped = Enumerable.Range(0, rounds.Values.Select(r => r.Count).DefaultIfEmpty().Max()).AsParallel().AsOrdered().Select(i =>
            Strip(source, pages.ToDictionary(p => p.Number, p => i < rounds[p].Count ? rounds[p][i].Select(x => x.Sequence).ToHashSet() : []), pages)).ToList();
        Parallel.ForEach(pages, new ParallelOptions { CancellationToken = ct }, p =>
        {
            if (rounds[p].Count == 0) return;
            HiddenText.Picture original;
            using (var picture = Render(source, p)) original = new(picture);
            for (int i = 0; i < rounds[p].Count; i++)
            {
                HiddenText.Picture without;
                using (var picture = Render(stripped[i], p)) without = new(picture);
                foreach (var piece in rounds[p][i])
                {
                    int seen = HiddenText.Seen(piece, original, without, original.Width / p.Width);
                    if (seen * 2 < piece.Letters.Count || HiddenText.Sliced(piece, original, without, original.Width / p.Width)) p.Hidden.Add(piece.Sequence);
                    if (seen == 0) p.Invisible.Add(piece.Sequence);
                }
            }
            // WordArt is drawn as shapes with invisible text below it: only reading the picture finds it.
            if (options.Ocr == OcrMode.Auto && p.Letters.Count(l => p.Hidden.Contains(l.TextSequence) && l.PointSize >= 14 && char.IsLetter(l.Value, 0)) >= 2)
                p.ReadImages = true;
        });

        // Text nobody can see is still found by search and copy, in the old language. It goes, if the page then looks exactly the same.
        byte[] cleaned = Strip(source, pages.ToDictionary(p => p.Number, p => p.Invisible), pages);
        Parallel.ForEach(pages.Where(p => p.Invisible.Count > 0), new ParallelOptions { CancellationToken = ct }, p =>
        {
            using SKBitmap before = Render(source, p), after = Render(cleaned, p);
            if (!HiddenText.Same(before, after)) p.Invisible.Clear();
        });
    }

    static byte[] Strip(byte[] source, Dictionary<int, HashSet<int>> remove, List<PageWork> pages, bool formulas = false)
    {
        using var doc = PdfReader.Open(new MemoryStream(source), PdfDocumentOpenMode.Modify);
        foreach (var p in pages.Where(p => formulas && p.Marks.Formulas.Count > 0))
        {
            var page = doc.Pages[p.Number - 1];
            var keep = p.Marks.Formulas.SelectMany(f => f.Formula.Sequences).ToHashSet();
            var form = new ContentStripper(doc, n => !keep.Contains(n), PageText.Advances(p.Letters)).Extract(page);
            var resources = page.Elements.GetDictionary("/Resources") ?? page.Resources;
            if (resources.Elements.GetDictionary("/XObject") is not { } objects) resources.Elements["/XObject"] = objects = new PdfSharp.Pdf.PdfDictionary(doc);
            objects.Elements[$"/TrMath{p.Number}"] = form.Reference;
        }
        foreach (var p in pages.Where(p => remove[p.Number].Count > 0))
            new ContentStripper(doc, remove[p.Number].Contains, PageText.Advances(p.Letters)).Strip(doc.Pages[p.Number - 1]);
        using var result = new MemoryStream();
        doc.Save(result, false);
        return result.ToArray();
    }

    /// Reads the file back: exactly the text meant to stay must be left, at the same place.
    void CheckStripped(byte[] stripped, List<PageWork> pages, Func<PageWork, IEnumerable<Letter>> expected)
    {
        using var pdf = PdfDocument.Open(stripped);
        foreach (var p in pages)
        {
            static string Key(Letter l) => $"{l.Value}@{Math.Round(l.StartBaseLine.X)},{Math.Round(l.StartBaseLine.Y)}";
            int left = pdf.GetPage(p.Number).Letters.Count, want = expected(p).Count();
            if (left != want) _warnings.Add($"Page {p.Number}: {left} original characters left, expected {want}. Old and new text may overlap.");
            else
            {
                int moved = pdf.GetPage(p.Number).Letters.Zip(expected(p)).Count(t => Key(t.First) != Key(t.Second)
                    && Math.Abs(t.First.StartBaseLine.X - t.Second.StartBaseLine.X) > 1);
                if (moved > 0) _warnings.Add($"Page {p.Number}: {moved} untranslated characters moved.");
            }
        }
    }

    /// Fine enough to measure and erase text. Claude reads this size as it is; for other models the picture is made smaller before it is sent.
    static SKBitmap Render(byte[] pdf, PageWork p)
    {
        static bool Fits(int w, int h)
        {
            int cols = (w + 27) / 28, rows = (h + 27) / 28;
            return Math.Max(cols, rows) * 28 <= 2576 && cols * rows <= 4784;
        }
        int width = 2576;
        while (!Fits(width, (int)MathF.Round(width * p.Height / p.Width))) width -= 4;
        lock (PdfiumLock)
            return Conversion.ToImage(pdf, new Index(p.Number - 1), null, new RenderOptions
            {
                Width = width, Height = (int)MathF.Round(width * p.Height / p.Width), WithAnnotations = true, WithFormFill = true,
            });
    }

    /// One row per line: 12 [47,380,92,392] s3 text. Only passages that look different from the rest of their line are tagged.
    static string[] DescribeLines(PageWork p)
    {
        int StyleId(TextStyle s)
        {
            if (!p.Styles.Contains(s)) p.Styles.Add(s);
            return p.Styles.IndexOf(s);
        }
        return p.Lines.Select((l, i) =>
        {
            var main = l.Dominant;
            var text = new StringBuilder();
            foreach (var r in l.Runs)
                if (r.Math != null) text.Append($"<f{r.Math.Id}>{r.Text}</f{r.Math.Id}>");
                else text.Append(string.IsNullOrWhiteSpace(r.Text) || LooksLike(r.Style, main) ? r.Text : $"<s{StyleId(r.Style)}>{r.Text}</s{StyleId(r.Style)}>");
            return $"{i} [{(int)l.Box.Left},{(int)l.Box.Top},{(int)l.Box.Right},{(int)l.Box.Bottom}]{(l.Angle == 0 ? "" : $" turned {l.Angle}")} s{StyleId(main)} {text.Replace('\n', ' ').Replace('\r', ' ')}";
        }).ToArray();
    }

    /// Accented letters often come from a second font. That is no change of style.
    static bool LooksLike(TextStyle a, TextStyle b) => a.Color == b.Color && a.Bold == b.Bold && a.Italic == b.Italic && Math.Abs(a.Size - b.Size) < 0.06f * b.Size
        && a.Underlined == b.Underlined && a.Link == b.Link && Math.Sign(a.Rise) == Math.Sign(b.Rise);

    void Compose(PageWork p, SKCanvas canvas)
    {
        var placed = new List<Placed>();
        var kept = new List<Line>();
        var used = new HashSet<int>();
        p.Remove.UnionWith(p.Invisible);

        foreach (var block in p.Text.Blocks)
        {
            var lines = block.Lines.Where(i => i >= 0 && i < p.Lines.Count && !p.Cut.Contains(i) && used.Add(i)).Select(i => p.Lines[i]).ToList();
            if (lines.Count == 0) continue;
            string source = string.Join(" ", lines.Select(l => l.Text));
            if (string.IsNullOrWhiteSpace(block.Text)) { kept.AddRange(lines); continue; }

            bool rtl = PageText.IsRtl(block.Text), turned = rtl != PageText.IsRtl(source);
            // A paragraph changes sides with its script. A short label stays where it is: it may belong to a drawing.
            string align = turned && lines.Count > 1 && block.Align != "center" ? rtl ? "right" : "left" : block.Align;
            var dominant = lines.SelectMany(l => l.Runs).Where(r => r.Math is null).DefaultIfEmpty(lines[0].Runs[0]).GroupBy(r => r.Style).MaxBy(g => g.Sum(r => r.Text.Length))!.Key;
            var box = Around(lines.Select(l => l.Box).ToList(), align);
            var underlines = lines.Where(l => l.Angle == 0).Select(l => p.Clean.FindUnderline(l.Box, l.Baseline)).OfType<Raster.Underline>().ToList();
            if (underlines.Count < lines.Count) underlines.Clear(); // only part of the text is underlined: the style of each passage tells
            foreach (var u in underlines) Cover(u.Rect, u.Background);
            if (underlines.Count == 0) foreach (var l in lines) CoverUnderlines(l);
            float pitch = lines.Count > 1 ? (lines.Max(l => l.Baseline) - lines.Min(l => l.Baseline)) / (lines.Count - 1) : 0;
            float leading = pitch > 0 ? Math.Clamp(pitch / lines.Max(l => l.Dominant.Size), 1.05f, 1.6f) : 1.17f;
            // Text without a tag has the style of the first line, but only tags tell that there is more than one style.
            var plain = block.Text.Contains("<s") ? lines[0].Dominant : dominant;
            var formulas = lines.SelectMany(l => l.Formulas).ToDictionary(m => m.Id);
            var runs = ParseRuns(block.Text, p.Styles, plain, formulas);
            foreach (var m in formulas.Values.Where(m => runs.All(r => r.Math != m)).ToList())
            {
                Warn(p, source, "lost the place of a formula in the translation, it was added at the end");
                runs.Add(new(" ", plain)); runs.Add(new(m.Text, plain, m));
            }
            if (underlines.Count > 0) runs = runs.Select(r => r with { Style = r.Style with { Underlined = false } }).ToList();
            // Straight on both sides: all lines but the last end at the same place.
            // LaTeX lets hyphens and commas stick out a little.
            float em = dominant.Size, edge = lines.Select(l => l.Box.Right).Order().ElementAt(lines.Count / 2);
            bool justify = lines.Count >= 4 && lines[0].Angle == 0 && block.Align != "center" && lines.SkipLast(1).All(l => Math.Abs(l.Box.Right - edge) < 0.6f * em)
                && lines.SkipLast(1).Count(l => Math.Abs(l.Box.Right - edge) < 1.2f) >= 0.6f * (lines.Count - 1) && lines.Skip(1).All(l => Math.Abs(l.Box.Left - box.Left) < 1.2f);
            if (justify)
            {
                box.Right = edge;
                float indent = lines[0].Box.Left - lines[1].Box.Left;
                if (indent > 0.5f * em && indent < 4 * em && align == "left" && !rtl) runs.Insert(0, new("", plain, new Formula(0, "", new(0, 0, indent, 0), 0, [])));
            }
            float hang = align == "left" && !rtl && lines[0].Angle == 0 ? ListIndent(lines, runs, em) : 0;
            placed.Add(new(runs, box, lines[0].Angle, align, lines.Count, leading, source, underlines.FirstOrDefault(), justify, hang));
            foreach (var l in lines) { p.Remove.UnionWith(l.Sequences); CoverFormulas(l); }
        }
        var forgotten = Enumerable.Range(0, p.Lines.Count).Where(i => !used.Contains(i)).ToList();
        kept.AddRange(forgotten.Select(i => p.Lines[i]));
        foreach (int i in forgotten.Where(i => !p.Cut.Contains(i) && p.Lines[i].Text.Any(char.IsLetter)))
            Warn(p, p.Lines[i].Text, "was not translated");

        // One drawing command can hold a translated and a kept line, like "Date: ____ (dd/mm)". It is removed whole, so the kept part is set again.
        var again = new HashSet<int>();
        for (bool more = true; more;)
        {
            more = false;
            for (int i = 0; i < p.Lines.Count; i++)
            {
                var l = p.Lines[i];
                if (again.Contains(i) || !kept.Contains(l) || !l.Sequences.Overlaps(p.Remove)) continue;
                again.Add(i); kept.Remove(l); p.Remove.UnionWith(l.Sequences); more = true;
                CoverUnderlines(l); CoverFormulas(l);
                placed.Add(new(l.Runs, l.Box, l.Angle, "left", 1, 1.17f, l.Text));
            }
        }

        int textBlocks = placed.Count;
        foreach (var item in p.Images.Items.Where(i => !string.IsNullOrWhiteSpace(i.Text)))
        {
            // The shadow of a heading is a picture of the same words behind the real text: it goes when the heading goes.
            var area = item.Lines.Select(l => new SKRect(l.X1 / p.Clean.Scale, l.Y1 / p.Clean.Scale, l.X2 / p.Clean.Scale, l.Y2 / p.Clean.Scale)).DefaultIfEmpty().Aggregate(SKRect.Union);
            if (p.Logos.Any(l => l.Contains(area.MidX, area.MidY))) continue;
            bool Shadows(string text, SKRect box) => Letters(text) == Letters(item.Source) && SKRect.Intersect(box, area) is var i && i.Width * i.Height > 0.4f * Math.Min(box.Width * box.Height, area.Width * area.Height);
            if (p.Lines.Any(l => kept.Contains(l) && Shadows(l.Text, l.Box))) continue;
            bool shadow = placed.Take(textBlocks).Any(t => Shadows(t.Source, t.Box));

            var erased = item.Lines.Select(l => p.Clean.EraseLine(l, item.Lines)).OfType<Raster.Erased>().ToList();
            float tallest = item.Lines.Select(l => l.Y2 - l.Y1).DefaultIfEmpty().Max() / p.Clean.Scale;
            if (erased.Count == 0) { Warn(p, item.Source, "was not found at the position the model gave, left as is"); continue; }
            foreach (var e in erased)
            {
                using var image = SKImage.FromBitmap(e.Patch);
                canvas.DrawImage(image, e.PatchRect, new SKSamplingOptions(SKFilterMode.Nearest));
                e.Patch.Dispose();
            }
            if (erased.Any(e => !e.Plain)) Warn(p, item.Source, "sits on a busy picture, check the background");
            if (shadow) continue;
            float size = Math.Max(4, Math.Min(tallest * 1.05f, erased.Max(e => e.Ink.Height)) / InkHeight(item.Source));
            var style = new TextStyle("Arial", size, erased.MaxBy(e => e.Ink.Width)!.Color, item.Bold, false, false);
            placed.Add(new([new(item.Text, style)], Around(erased.Select(e => e.Ink).ToList(), item.Align), 0, item.Align, erased.Count, 1.17f, item.Source));
        }

        EvenOutColors(placed, textBlocks, p.Clean.Scale);
        EvenOutSizes(placed, placed.Count - textBlocks);

        var bounds = placed.Where(t => t.Angle == 0).Select(t => t.Box).Concat(kept.Where(l => l.Angle == 0).Select(l => l.Box)).DefaultIfEmpty().Aggregate(SKRect.Union);
        // Try every text on its own first. Neighbours of the same size then share the smallest result, so a list does not mix sizes.
        var room = placed.Select(t => Room(t, [])).ToList();
        var factor = placed.Select((t, i) => TextLayout.Fit(t.Runs, t.Box, room[i], t.Align, t.Leading, t.LineCount, hang: t.Hang) is { Fits: true } f ? f.Layout.Factor : 1).ToList();
        var shared = ShareSizes(placed, factor);

        // Every original position is an obstacle for the others; so is everything already set.
        var occupied = new List<SKRect>();
        for (int n = 0; n < placed.Count; n++)
        {
            var t = placed[n];
            var (layout, box, fits) = TextLayout.Fit(t.Runs, t.Box, Room(t, occupied), t.Align, t.Leading, t.LineCount, shared[n], t.Hang);
            SKRect area;
            canvas.Save();
            if (!fits && Upright(t, occupied) is { } up)
            {
                // A narrow, tall cell held vertical Japanese or one word per line: turn the text instead of breaking words.
                (fits, layout, area) = (true, up.Layout, up.Space);
                canvas.Translate(area.Left, area.Bottom);
                canvas.RotateDegrees(-90);
                TextLayout.Draw(canvas, up.Layout, up.Box, up.Box, "center", true, null);
            }
            else
            {
                canvas.RotateDegrees(t.Angle);
                area = TextLayout.Draw(canvas, layout, t.Box, box, t.Align, t.Middle, t.Underline, p.Marks, t.Justify);
            }
            canvas.Restore();
            if (t.Angle == 0) occupied.Add(area);

            if (!fits) Warn(p, t.Source, "does not fit even at the smallest size");
            else if (layout.Factor < 0.7f) Warn(p, t.Source, $"was reduced to {layout.Factor:P0} of its size");
            if (TextLayout.MissingGlyphs(t.Runs)) Warn(p, t.Source, "needs a font that is not installed");
            string result = string.Concat(t.Runs.Select(r => r.Text));
            if (!SameNumbers(t.Source, result)) Warn(p, t.Source, $"has different numbers in the translation: \"{result}\"");
            CheckTerms(p, Plain(t.Source), Plain(result));
        }

        SKRect Room(Placed t, List<SKRect> taken, bool sideways = false)
        {
            if (t.Angle != 0) return t.Box;
            // The lines of a long paragraph keep a visible distance to text beside them.
            float apart = t.LineCount >= 4 ? 0.9f * t.Runs.Max(r => r.Style.Size) : 0;
            var others = kept.Select(l => Turned(l.Box, l.Angle)).Concat(placed.Where(o => o != t).Select(o => o.OnPage)).OfType<SKRect>().Concat(taken).Where(o => !Overlaps(o, t.Box))
                .Select(o => o.Left > t.Box.Right ? new SKRect(Math.Max(t.Box.Right, o.Left - apart), o.Top, o.Right, o.Bottom) : o).ToList();
            float side = Math.Max(t.Box.Width * 0.6f, t.Box.Height * 5), more = Math.Max(t.Box.Height * 0.5f, t.Runs.Max(r => r.Style.Size) * 1.3f);
            if (sideways) return p.Clean.Grow(t.Box, t.Box.Width, 2 * t.Box.Height, t.Box.Width, 2 * t.Box.Height, others);
            float margin = Math.Max(p.Width * 0.01f, bounds.Left); // keep the page's own margin
            float right = Math.Clamp(Math.Max(bounds.Right, p.Width - margin) - t.Box.Right, 0, side);
            // A paragraph with straight edges fills a column: more width would close the gap to the next one.
            if (t.Justify) (side, right) = (0, 0);
            return p.Clean.Grow(t.Box, t.Align == "left" ? 0 : side, t.Middle ? more : 0, t.Align == "right" ? 0 : right, more, others);
        }

        (TextLayout.Laid Layout, SKRect Box, SKRect Space)? Upright(Placed t, List<SKRect> taken)
        {
            if (t.Angle != 0 || t.Runs.Any(r => r.Math != null || r.Text.Any(c => c >= 0x2E80))) return null;
            var space = Room(t, taken, sideways: true);
            if (space.Height < 1.5f * space.Width) return null;
            var turned = new SKRect(0, 0, space.Height, space.Width);
            var runs = t.Runs.Select(r => r with { Text = r.Text.Replace('\n', ' ') }).ToList();
            var (layout, _, fits) = TextLayout.Fit(runs, turned, turned, "center", 1.1f, 1);
            return fits ? (layout, turned, space) : null;
        }

        void Cover(SKRect rect, SKColor color)
        {
            using var paint = new SKPaint { Color = color };
            canvas.DrawRect(rect, paint);
        }
        void CoverUnderlines(Line l)
        {
            foreach (var u in l.Underlines)
                if (p.Clean.Plain(l.Box) is { } color) Cover(new(u.Left - 0.5f, u.Top - 0.4f, u.Right + 0.5f, u.Bottom + 0.4f), color);
        }
        // Fraction bars and roots are lines on the page. They move with the formula.
        void CoverFormulas(Line l)
        {
            foreach (var m in l.Formulas)
                if (p.Clean.HasInk(m.Box, m.Box) && p.Clean.Plain(m.Box) is { } color) Cover(m.Box, color);
        }

        // Where a block starts: a check box or bullet drawn in front of the first line belongs to the page, not to the text.
        SKRect Around(List<SKRect> lines, string align)
        {
            var all = lines.Aggregate(SKRect.Union);
            var first = lines.MinBy(l => l.Top);
            var before = new SKRect(all.Left, first.Top + first.Height * 0.15f, first.Left - 0.5f, first.Bottom - first.Height * 0.15f);
            if (align == "left" && lines.Count > 1 && first.Left - all.Left > 1 && p.Clean.HasInk(before, first)) all.Left = first.Left;
            if (align == "left" && p.Clean.CheckBox(all, first.Height) is { } edge)
            {
                all.Left = Math.Max(all.Left, edge + 0.15f * first.Height);
                all.Right = Math.Max(all.Right, all.Left + first.Height);
            }
            return all;
        }

        static string Letters(string s) => string.Concat(s.Normalize(NormalizationForm.FormC).Where(char.IsLetterOrDigit)).ToLowerInvariant();
        static bool Overlaps(SKRect a, SKRect b)
        {
            var i = SKRect.Intersect(a, b);
            return i.Width > 0.5f && i.Height > 0.5f;
        }
    }

    /// Lists and table columns: texts of one size, stacked closely with the same left edge, are set in one size.
    static List<float> ShareSizes(List<Placed> placed, List<float> factor)
    {
        var shared = factor.ToList();
        var done = new HashSet<int>();
        for (int i = 0; i < placed.Count; i++)
        {
            if (!done.Add(i)) continue;
            var group = new List<int> { i };
            for (int k = 0; k < group.Count; k++)
                for (int j = 0; j < placed.Count; j++)
                    if (!done.Contains(j) && Neighbours(placed[group[k]], placed[j])) { done.Add(j); group.Add(j); }
            float smallest = group.Min(j => factor[j]);
            // One extreme case should not pull a whole list down with it.
            foreach (int j in group) shared[j] = Math.Min(factor[j], Math.Max(smallest, 0.8f));
        }
        return shared;

        static bool Neighbours(Placed a, Placed b)
        {
            float size = a.Runs.Max(r => r.Style.Size), gap = Math.Max(a.Box.Top, b.Box.Top) - Math.Min(a.Box.Bottom, b.Box.Bottom);
            return a.Angle == b.Angle && a.Align == b.Align && a.Align == "left" && Math.Abs(size - b.Runs.Max(r => r.Style.Size)) < 0.6f
                && Math.Abs(a.Box.Left - b.Box.Left) < size * 0.4f && gap < size * 0.8f;
        }
    }

    /// "valve" inside "safety valve": only the longest term counts.
    void CheckTerms(PageWork p, string source, string result)
    {
        if (source == result) return;
        var present = _terms.Where(t => HasTerm(source, Plain(t.Source))).ToList();
        foreach (var term in present.Where(t => !Uses(result, Plain(t.Target)) && !present.Any(o => o != t && Plain(o.Source).Contains(Plain(t.Source)))))
        {
            if (!_offTerms.TryGetValue(term, out var where)) _offTerms[term] = where = [];
            where.Add(p.Number);
        }
    }

    /// As whole words, not "art" inside "part". Japanese and Chinese have no spaces to go by.
    static bool HasTerm(string text, string term) =>
        term.Any(c => c >= 0x2E80) ? text.Contains(term) : Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(term)}(?![\p{{L}}\p{{N}}])");

    /// "inspected" and "inspections" both count as "inspection": only the start of each word has to match.
    static bool Uses(string text, string target) =>
        text.Contains(target) || Regex.Matches(target, @"[\p{L}\p{N}]+").Select(m => m.Value).All(w => text.Contains(w.Length > 5 ? w[..Math.Max(5, w.Length * 2 / 3)] : w));

    static readonly string[][] SmallNumbers = [["1", "one", "once", "first", "single"], ["2", "two", "twice", "second", "both"], ["3", "three", "third"], ["4", "four"], ["5", "five", "fifth"]];

    /// "1 time" may become "once". Everything else must match.
    static bool SameNumbers(string source, string result)
    {
        // Arabic, Hindi or Thai digits count as their value.
        static HashSet<string> Numbers(string s) => Regex.Matches(s.Normalize(NormalizationForm.FormKC), @"\d+").Select(m => string.Concat(m.Value.Select(c => (int)char.GetNumericValue(c)))).ToHashSet();
        HashSet<string> a = Numbers(source), b = Numbers(result);
        a.RemoveWhere(n => !b.Contains(n) && SmallNumbers.Any(w => w[0] == n && w.Skip(1).Any(x => Regex.IsMatch(result, $@"\b{x}\b", RegexOptions.IgnoreCase))));
        return a.SetEquals(b);
    }

    /// Height of a printed line as a share of the font size, judged from the letters in it.
    static float InkHeight(string text)
    {
        string plain = text.Normalize(NormalizationForm.FormD);
        bool cjk = text.Any(c => c >= 0x2E80), marks = plain.Any(c => c is >= '\u0300' and <= '\u0322');
        bool below = plain.Any(c => "gjpqy,;()\u0323".Contains(c));
        return Math.Max(cjk ? 0.92f : 0, (marks ? 0.92f : 0.73f) + (below ? 0.21f : 0));
    }

    /// Sizes measured from pixels scatter a little; text that was the same size should stay the same size.
    static void EvenOutSizes(List<Placed> placed, int fromImages)
    {
        var order = Enumerable.Range(placed.Count - fromImages, fromImages).OrderBy(i => placed[i].Runs[0].Style.Size).ToList();
        while (order.Count > 0)
        {
            float smallest = placed[order[0]].Runs[0].Style.Size;
            var group = order.TakeWhile(i => placed[i].Runs[0].Style.Size <= smallest * 1.25f).ToList();
            float size = MathF.Round(placed[group[group.Count / 2]].Runs[0].Style.Size * 2) / 2;
            foreach (int i in group)
                placed[i] = placed[i] with { Runs = placed[i].Runs.Select(r => r with { Style = r.Style with { Size = size } }).ToList() };
            order.RemoveRange(0, group.Count);
        }
    }

    void Warn(PageWork p, string text, string problem) =>
        _warnings.Add($"Page {p.Number}: \"{(text.Length > 60 ? text[..60] + "…" : text)}\" {problem}.");

    /// Small black print in a picture has coloured edges, so each text seems to have its own shade. Where most of it is nearly black, all of it is.
    static void EvenOutColors(List<Placed> placed, int first, float scale)
    {
        static int High(SKColor c) => Math.Max(c.Red, Math.Max(c.Green, c.Blue));
        static int Low(SKColor c) => Math.Min(c.Red, Math.Min(c.Green, c.Blue));
        var dark = Enumerable.Range(first, placed.Count - first).Where(i => placed[i].Runs[0].Style is var s && s.Size * scale < 30 && High(s.Color) < 150 && High(s.Color) - Low(s.Color) < 90)
            .OrderBy(i => High(placed[i].Runs[0].Style.Color)).ToList();
        if (dark.Count < 5) return;
        var black = placed[dark[dark.Count / 5]].Runs[0].Style.Color;
        if (High(black) > 60) return;
        foreach (int i in dark) placed[i] = placed[i] with { Runs = placed[i].Runs.Select(r => r with { Style = r.Style with { Color = black } }).ToList() };
    }

    /// Keeps the space between a list mark and its words. Returns how far the lines after the first are moved in.
    static float ListIndent(List<Line> lines, List<Run> runs, float em)
    {
        if (lines[0].TextStart is not { } start || runs.Count == 0 || runs[0].Math != null || runs.Any(r => r.Text.Contains('\n'))) return 0;
        // The mark can be a passage of its own, in the font for symbols.
        var mark = PageText.Bullet.Match(string.Concat(runs.TakeWhile(r => r.Math is null).Select(r => r.Text)));
        if (!mark.Success) return 0;
        float gap = start - lines[0].Box.Left, hang = lines.Count > 1 ? lines.Skip(1).Min(l => l.Box.Left) - lines[0].Box.Left : gap;
        if (gap > 5 * em || hang > 5 * em) return 0;
        string sign = mark.Value.TrimEnd();
        if (runs[0].Text.Length >= sign.Length)
        {
            float space = gap - TextLayout.Width(runs[0] with { Text = sign });
            string rest = runs[0].Text[sign.Length..].TrimStart();
            if (space > 0.1f * em)
            {
                if (rest.Length == 0 && runs.Count > 1) runs[1] = runs[1] with { Text = runs[1].Text.TrimStart() };
                var style = runs[0].Style;
                runs[0] = runs[0] with { Text = sign };
                runs.Insert(1, new("", style, new Formula(0, "", new(0, 0, space, 0), 0, [])));
                if (rest.Length > 0) runs.Insert(2, new(rest, style));
            }
        }
        return hang > 0.3f * em ? hang : 0;
    }

    static List<Run> ParseRuns(string text, List<TextStyle> styles, TextStyle fallback, Dictionary<int, Formula> formulas)
    {
        var runs = new List<Run>();
        var style = fallback;
        // <f3/>, or with the words of the formula inside, as in the question. Each formula is set once.
        foreach (string part in Regex.Split(text, @"(</?s\d+>|<f\d+\s*/>|<f\d+>.*?</f\d+>)", RegexOptions.Singleline))
        {
            if (Regex.Match(part, @"^<f(\d+)") is { Success: true } f)
            {
                if (formulas.TryGetValue(int.Parse(f.Groups[1].Value), out var formula) && runs.All(r => r.Math != formula)) runs.Add(new(formula.Text, style with { Link = 0, Underlined = false }, formula));
                continue;
            }
            if (Regex.Match(part, @"^<(/?)s(\d+)>$") is { Success: true } m)
                style = m.Groups[1].Length == 0 && int.Parse(m.Groups[2].Value) is var id && id < styles.Count ? styles[id] : fallback;
            else if (part.Length > 0) runs.Add(new(part, style));
        }
        return runs;
    }

    static void Merge(byte[] stripped, MemoryStream overlay, List<PageWork> pages, Dictionary<string, string> titles, string output)
    {
        using var doc = PdfReader.Open(new MemoryStream(stripped), PdfDocumentOpenMode.Modify);
        doc.Options.CompressContentStreams = true;
        overlay.Position = 0;
        using var form = XPdfForm.FromStream(FontSubset.Apply(overlay));
        for (int i = 0; i < pages.Count; i++)
        {
            form.PageNumber = i + 1;
            var page = doc.Pages[pages[i].Number - 1];
            // The overlay is in displayed coordinates. PDFsharp draws relative to an unrotated media box.
            if (page.Elements.ContainsKey("/CropBox"))
            {
                var crop = page.CropBox;
                page.Elements.Remove("/CropBox");
                page.MediaBox = crop;
            }
            int rotate = ((page.Rotate % 360) + 360) % 360;
            page.Rotate = 0;
            using (var g = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append))
            {
                double w = page.MediaBox.Width, h = page.MediaBox.Height;
                g.TranslateTransform(page.MediaBox.X1, -page.MediaBox.Y1);
                if (rotate == 90) g.MultiplyTransform(new XMatrix(0, -1, 1, 0, 0, h));
                else if (rotate == 180) g.MultiplyTransform(new XMatrix(-1, 0, 0, -1, w, h));
                else if (rotate == 270) g.MultiplyTransform(new XMatrix(0, 1, -1, 0, w, 0));
                g.DrawImage(form, 0, 0, pages[i].Width, pages[i].Height);
            }
            page.Rotate = rotate;
            DrawFormulas(page, pages[i]);
            MoveLinks(page, pages[i]);
        }
        foreach (var b in Bookmarks(doc))
            if (titles.TryGetValue(b.Elements.GetString("/Title"), out string? title)) b.Elements["/Title"] = new PdfSharp.Pdf.PdfString(title, PdfSharp.Pdf.PdfStringEncoding.Unicode);
        if (titles.TryGetValue(doc.Info.Title, out string? name)) doc.Info.Title = name;
        doc.Save(output);
    }

    /// Shows the page's own drawing of a formula at its new place, cut to the formula.
    static void DrawFormulas(PdfSharp.Pdf.PdfPage page, PageWork p)
    {
        if (p.Marks.Formulas.Count == 0) return;
        var content = new StringBuilder();
        foreach (var (formula, x, baseline, scale) in p.Marks.Formulas)
        {
            var (from, to) = (p.Frame.ToFile(formula.Box.Left, formula.Baseline), p.Frame.ToFile(x, baseline));
            var clip = p.Frame.ToFile(SKRect.Inflate(formula.Box, 0.6f, 0.3f));
            content.Append(FormattableString.Invariant($"q {scale:0.####} 0 0 {scale:0.####} {to.X - scale * from.X:0.###} {to.Y - scale * from.Y:0.###} cm {clip.X1:0.##} {clip.Y1:0.##} {clip.Width:0.##} {clip.Height:0.##} re W n /TrMath{p.Number} Do Q\n"));
        }
        page.Contents.AppendContent().CreateStream(Encoding.Latin1.GetBytes(content.ToString()));
    }

    static void MoveLinks(PdfSharp.Pdf.PdfPage page, PageWork p)
    {
        foreach (var link in p.Links.GroupBy(l => l.Id))
        {
            var places = p.Marks.Links.Where(l => l.Link == link.Key).Select(l => l.Rect).GroupBy(r => MathF.Round(r.Top)).Select(g => g.Aggregate(SKRect.Union)).ToList();
            var parts = link.ToList();
            for (int i = 0; i < parts.Count && places.Count > 0; i++)
            {
                // Fewer clickable areas than lines: the last one covers the rest.
                var place = i == parts.Count - 1 && places.Count > i ? places.Skip(i).Aggregate(SKRect.Union) : places[Math.Min(i, places.Count - 1)];
                var annotation = page.Elements.GetArray("/Annots")!.Elements.GetDictionary(parts[i].Annotation)!;
                annotation.Elements.SetRectangle("/Rect", p.Frame.ToFile(place));
                annotation.Elements.Remove("/QuadPoints");
            }
        }
    }

    static byte[] ImageToPdf(string path)
    {
        using var image = SKImage.FromEncodedData(path) ?? throw new TranslationException($"Cannot read image: {path}");
        float scale = 842f / Math.Max(image.Width, image.Height); // long edge of A4
        using var ms = new MemoryStream();
        using (var doc = SKDocument.CreatePdf(ms))
        {
            doc.BeginPage(image.Width * scale, image.Height * scale)
                .DrawImage(image, new SKRect(0, 0, image.Width * scale, image.Height * scale), new SKSamplingOptions(SKFilterMode.Linear));
            doc.EndPage();
            doc.Close();
        }
        return ms.ToArray();
    }
}
