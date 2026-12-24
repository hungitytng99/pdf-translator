using System.Text.RegularExpressions;
using SkiaSharp;

namespace PdfTranslator;

/// <summary>Reads the lines of one page and gets the translation of its text and of its pictures.</summary>
/// <param name="source">the document as it is</param>
/// <param name="blank">the document without its text</param>
sealed class PageTranslator(byte[] source, byte[] blank, DocumentFacts facts, ModelTranslator model, BatchJobs jobs, bool batch, Progress progress, TranslationMemory? memory = null)
{
    // The pictures of a page are about a hundred megabytes. A batch starts all pages at once, so only some of them read their pictures at a time.
    static readonly int Together = Math.Clamp(Environment.ProcessorCount, 1, 8);
    readonly SemaphoreSlim _reading = new(Together);

    public async Task TranslateAsync(PageWork p, CancellationToken ct)
    {
        using var pictures = new Pictures(source, blank, p);
        Task<TextReply> text;
        Task<ImageReply> images;
        await _reading.WaitAsync(ct);
        try
        {
            using (var picture = PageRenderer.Render(source, p))
            {
                pictures.Keep(PageRenderer.Smaller(picture));
                p.Clean = pictures.Clean(clean => clean);
                // Hidden text is the OCR layer of a scan: the picture itself is read instead.
                p.Lines = PageText.Lines(p.Letters.Where(l => !p.Hidden.Contains(l.TextSequence) && !p.Unreadable.Contains(l.TextSequence)), p.Height, p.Clean.HasRule,
                    p.Clean.Underlines, p.Links.Select(l => (l.Box, l.Id)).ToList(), p.Clean.HasBorder);
                using var seen = new Raster(picture, p.Clean.Scale);
                MatchColors(p, seen);
            }
            // A footer partly covered by a drawing: translating the piece that sticks out would leave two languages in one line.
            p.Cut = Enumerable.Range(0, p.Lines.Count).Where(i => p.Lines[i] is var l && facts.Furniture.Any(f => f.Text.Length > l.Text.Length && f.Text.Contains(l.Text) && f.Box.Contains(l.Box.MidX, l.Box.MidY))
                // A formula on its own line stays where it is.
                || p.Lines[i].Formulas.Any() && !p.Lines[i].Runs.Any(r => r.Math is null && r.Text.Any(char.IsLetter))).ToHashSet();

            // Both build their requests, pictures included, before they return.
            text = p.Lines.Where((_, i) => !p.Cut.Contains(i)).Any(l => l.Text.Any(char.IsLetter))
                ? TranslateLinesAsync(p, pictures, ct) : Task.FromResult(p.Text);
            images = p.ReadImages ? ReadPicturesAsync(p, pictures, ct) : Task.FromResult(p.Images);
        }
        finally
        {
            // The replies can take minutes, in a batch hours. Few pages need a picture again after that; for those it is made again.
            p.Clean = null!;
            pictures.Release();
            // No page is reading: the memory that is kept for the next one is not needed while all wait.
            if (_reading.Release() == Together - 1) Raster.Trim();
        }
        await jobs.PageReadyAsync(ct);
        try
        {
            await Task.WhenAll(text, images);
            (p.Text, p.Images) = (await text, await images);
        }
        catch (TranslationException e) when (e.FromReply)
        {
            // Half a page in the new language would be worse than a page in the old one.
            p.Failed = e.Message;
            progress.Page($"page {p.Number}: not translated, {e.Message}", !batch);
            return;
        }
        progress.Page($"page {p.Number}: {p.Text.Blocks.Count(b => b.Text.Length > 0)} text blocks, {p.Images.Items.Length} image texts", !batch);
    }

    async Task<TextReply> TranslateLinesAsync(PageWork p, Pictures pictures, CancellationToken ct)
    {
        string[] described = StyleTags.Describe(p);
        var ids = Enumerable.Range(0, p.Lines.Count).Where(i => !p.Cut.Contains(i)).ToList();
        // What was translated before is not asked for again.
        var remembered = memory?.Find(p.Lines, ids) ?? [];
        var known = remembered.SelectMany(b => b.Lines).ToHashSet();
        var open = ids.Where(i => !known.Contains(i)).ToList();
        var parts = open.Any(i => p.Lines[i].Text.Any(char.IsLetter)) ? PageParts.Split(p.Lines, open, p.Clean) : [];
        var (first, repeats) = PageParts.FindRepeats(p.Lines, parts);
        Task<TextReply> Ask(IEnumerable<int> lines, string part, bool batch, bool draft = false) =>
            pictures.Original(original => model.TranslateTextAsync(p.Number, string.Join('\n', lines.Select(i => described[i])), original, p.Before, p.After, part, batch, ct, draft));
        // The cheaper model goes first. Its translation stands when nothing is visibly wrong with it.
        async Task<TextReply> AskFirst(List<int> lines, string part)
        {
            if (!model.HasCheap) return await Ask(lines, part, true);
            try
            {
                var draft = await Ask(lines, part, false, draft: true);
                if (Usable(p, lines, draft))
                {
                    Interlocked.Increment(ref model.DraftsKept);
                    return draft;
                }
            }
            catch (TranslationException e) when (e.FromReply) { }
            Interlocked.Increment(ref model.DraftsReplaced);
            var again = Ask(lines, part, true);
            pictures.Release(); // made again for this request, and not needed while it is answered
            return await again;
        }

        var replies = await Task.WhenAll(first.Select((part, n) => AskFirst(part, parts.Count == 1 ? "" : $"-{n + 1}")).ToList());
        var blocks = remembered.Concat(replies.SelectMany(r => r.Blocks)).ToList();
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
        memory?.Add(p.Lines, blocks);
        return new([.. JoinCells(p, blocks, (rect, vertical) => pictures.Clean(clean => clean.HasRule(rect, vertical)))]);
    }

    /// <summary>
    /// Whether a translation of the cheaper model can stand. Only what can be checked without knowing the languages:
    /// it names the lines it was given and each once, it leaves out few of them, it changes no number, and it changed most lines that have words.
    /// </summary>
    internal static bool Usable(PageWork p, List<int> asked, TextReply reply)
    {
        var given = asked.ToHashSet();
        var answered = new HashSet<int>();
        foreach (var block in reply.Blocks)
            foreach (int i in block.Lines)
                if (!given.Contains(i) || !answered.Add(i)) return false;
        var worded = asked.Where(i => p.Lines[i].Text.Any(char.IsLetter)).ToList();
        if (answered.Count(i => p.Lines[i].Text.Any(char.IsLetter)) < 0.9f * worded.Count) return false;

        static string Bare(string text) => Regex.Replace(text, @"</?[sf]\d+\s*/?>", "");
        static string Letters(string text) => string.Concat(text.Where(char.IsLetterOrDigit));
        // Lines with words that come back as they were, or are said to stay as they are.
        int unchanged = 0;
        foreach (var block in reply.Blocks)
        {
            int words = block.Lines.Count(i => p.Lines[i].Text.Any(char.IsLetter));
            if (block.Text.Length == 0) { unchanged += words; continue; }
            string source = string.Join(" ", block.Lines.Select(i => p.Lines[i].Text)), text = Bare(block.Text);
            if (!PageComposer.SameNumbers(source, text)) return false;
            if (Letters(source) == Letters(text)) unchanged += words;
        }
        // A page may rightly stay as it is, in names and codes or because it is in the language already. Whether it does is for the main model to say.
        return unchanged * 2 <= worded.Count;
    }

    /// A translated title and an unchanged code below it, like "Invoice" and "(A4)", are one cell. Left apart, the taller new text would run into the kept line.
    /// <param name="hasRule">is there a drawn line in this rectangle of the page</param>
    static List<TextBlockResult> JoinCells(PageWork p, List<TextBlockResult> blocks, Func<SKRect, bool, bool> hasRule)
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
                    && !hasRule(new(Math.Min(above.Left, line.Box.Left), above.MidY, Math.Max(above.Right, line.Box.Right), line.Box.MidY), false);
            }
            int at = blocks.FindIndex(b => !string.IsNullOrWhiteSpace(b.Text) && valid.Contains(b) && SameCell(b));
            if (at < 0) continue;
            var block = blocks[at];
            string text = StyleTags.LooksLike(line.Dominant, p.Lines[block.Lines[0]].Dominant) ? line.Text : $"<s{p.Styles.IndexOf(line.Dominant)}>{line.Text}</s{p.Styles.IndexOf(line.Dominant)}>";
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
        return blocks.Select(b => b with
        {
            Text = Regex.Replace(b.Text, @"(?<![\p{L}-])(\p{L}{2,})-(\p{Ll}{2,})(?![\p{L}-])",
            m => words.Contains((m.Groups[1].Value + m.Groups[2].Value).ToLowerInvariant()) ? m.Groups[1].Value + m.Groups[2].Value : m.Value)
        }).ToList();
    }

    async Task<ImageReply> ReadPicturesAsync(PageWork p, Pictures pictures, CancellationToken ct)
    {
        var look = pictures.Clean(clean => model.PictureHasTextAsync(p.Number, clean.Bitmap, ct));
        bool waited = !look.IsCompleted;
        if (!await look) return new([]);
        var requests = pictures.Clean(clean =>
        {
            var strips = PageParts.Strips(clean);
            if (strips.Count == 1) return Task.WhenAll(model.TranslateImageAsync(p.Number, clean.Bitmap, 0, "", ct));
            return Task.WhenAll(strips.Select((s, n) =>
            {
                using var strip = new SKBitmap(clean.Bitmap.Width, s.Bottom - s.Top, clean.Bitmap.ColorType, clean.Bitmap.AlphaType);
                using (var canvas = new SKCanvas(strip)) canvas.DrawBitmap(clean.Bitmap, 0, -s.Top, new SKSamplingOptions(SKFilterMode.Nearest));
                return model.TranslateImageAsync(p.Number, strip, s.Top, $"-{n + 1}", ct); // encodes the picture before it returns
            }).ToList());
        });
        if (waited) pictures.Release(); // made again for these requests, and not needed while they are answered
        return new((await requests).SelectMany(r => r.Items).ToArray());
    }

    /// <summary>
    /// The pictures of one page: the page as the model sees it, and the page without its text.
    /// They can be let go at any time. Whoever asks for one afterwards gets it made again.
    /// </summary>
    sealed class Pictures(byte[] source, byte[] blank, PageWork p) : IDisposable
    {
        readonly object _lock = new();
        SKBitmap? _original, _blank;
        Raster? _clean;

        public void Keep(SKBitmap original)
        {
            lock (_lock) _original = original;
        }

        public T Original<T>(Func<SKBitmap, T> use)
        {
            lock (_lock)
            {
                if (_original is null)
                {
                    using var picture = PageRenderer.Render(source, p);
                    _original = PageRenderer.Smaller(picture);
                }
                return use(_original);
            }
        }

        public T Clean<T>(Func<Raster, T> use)
        {
            lock (_lock)
            {
                if (_clean is null)
                {
                    _blank = PageRenderer.Render(blank, p);
                    _clean = new Raster(_blank, _blank.Width / p.Width);
                }
                return use(_clean);
            }
        }

        public void Release()
        {
            lock (_lock)
            {
                _original?.Dispose();
                _clean?.Dispose();
                _blank?.Dispose();
                (_original, _clean, _blank) = (null, null, null);
            }
        }

        public void Dispose() => Release();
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
}
