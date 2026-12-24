using SkiaSharp;

namespace PdfTranslator;

/// <summary>Marks text that nobody can see: takes it away piece by piece and looks whether the picture of the page changes.</summary>
static class HiddenTextFinder
{
    /// <param name="readPictures">read the pictures of pages where large hidden text points to WordArt</param>
    public static void Mark(byte[] source, List<PageWork> pages, bool readPictures, CancellationToken ct)
    {
        var rounds = pages.ToDictionary(p => p, p => HiddenText.Rounds(p.Letters, p.Height));
        var stripped = Enumerable.Range(0, rounds.Values.Select(r => r.Count).DefaultIfEmpty().Max()).AsParallel().AsOrdered().Select(i =>
            TextRemover.Remove(source, pages.ToDictionary(p => p.Number, p => i < rounds[p].Count ? rounds[p][i].Select(x => x.Sequence).ToHashSet() : []), pages)).ToList();
        // The pictures of a page are tens of megabytes each: not more pages at a time than can be worked on.
        int together = Math.Clamp(Environment.ProcessorCount, 1, 8);
        Parallel.ForEach(pages, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = together }, p =>
        {
            if (rounds[p].Count == 0) return;
            HiddenText.Picture made;
            using (var picture = PageRenderer.Render(source, p)) made = new(picture);
            using var original = made;
            for (int i = 0; i < rounds[p].Count; i++)
            {
                HiddenText.Picture shown;
                using (var picture = PageRenderer.Render(stripped[i], p)) shown = new(picture);
                using var without = shown;
                foreach (var piece in rounds[p][i])
                {
                    int seen = HiddenText.Seen(piece, original, without, original.Width / p.Width);
                    if (seen * 2 < piece.Letters.Count || HiddenText.Sliced(piece, original, without, original.Width / p.Width)) p.Hidden.Add(piece.Sequence);
                    if (seen == 0) p.Invisible.Add(piece.Sequence);
                }
            }
            // WordArt is drawn as shapes with invisible text below it: only reading the picture finds it.
            if (readPictures && p.Letters.Count(l => p.Hidden.Contains(l.TextSequence) && l.PointSize >= 14 && char.IsLetter(l.Value, 0)) >= 2)
                p.ReadImages = true;
        });

        // Text nobody can see is still found by search and copy, in the old language. It goes, if the page then looks exactly the same.
        byte[] cleaned = TextRemover.Remove(source, pages.ToDictionary(p => p.Number, p => p.Invisible), pages);
        Parallel.ForEach(pages.Where(p => p.Invisible.Count > 0), new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = together }, p =>
        {
            using SKBitmap before = PageRenderer.Render(source, p), after = PageRenderer.Render(cleaned, p);
            if (!HiddenText.Same(before, after)) p.Invisible.Clear();
        });
    }
}
