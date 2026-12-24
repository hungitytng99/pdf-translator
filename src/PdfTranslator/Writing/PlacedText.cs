using SkiaSharp;

namespace PdfTranslator;

/// <summary>A translated text, ready to be set at the place of the original.</summary>
sealed record Placed(List<Run> Runs, SKRect Box, float Angle, string Align, int LineCount, float Leading, string Source, Raster.Underline? Underline = null, bool Justify = false, float Hang = 0)
{
    public bool Middle => Align == "center";
    /// Where it stands on the page. Text at an odd angle, like a watermark, does not take up room.
    public SKRect? OnPage => Turned(Box, Angle);

    public static SKRect? Turned(SKRect box, float angle) => angle == 0 ? box : angle % 90 == 0 ? SKMatrix.CreateRotationDegrees(angle).MapRect(box) : null;
}

/// <summary>Text that looked alike in the original should still look alike.</summary>
static class EvenLook
{
    /// Lists and table columns: texts of one size, stacked closely with the same left edge, are set in one size.
    public static List<float> ShareSizes(List<Placed> placed, List<float> factor)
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

    /// Sizes measured from pixels scatter a little; text that was the same size should stay the same size.
    public static void Sizes(List<Placed> placed, int fromImages)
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

    /// Small black print in a picture has coloured edges, so each text seems to have its own shade. Where most of it is nearly black, all of it is.
    public static void Colors(List<Placed> placed, int first, float scale)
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
}
