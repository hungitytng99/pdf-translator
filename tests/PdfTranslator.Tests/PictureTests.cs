using SkiaSharp;
using Xunit;

namespace PdfTranslator.Tests;

/// Text inside a picture: the old letters go, what is behind them stays.
public sealed class PictureTests : DocumentTest
{
    static void Fill(SKCanvas c, SKRect area, SKColor color)
    {
        using var paint = new SKPaint { Color = color };
        c.DrawRect(area, paint);
    }

    static readonly Dictionary<string, (SKColor Text, Action<SKCanvas> Draw)> Backgrounds = new()
    {
        ["white"] = (SKColors.Black, _ => { }
        ),
        ["coloured cell"] = (SKColors.White, c => Fill(c, new(150, 180, 850, 360), new(20, 80, 180))),
        ["two colours"] = (SKColors.Black, c => { Fill(c, new(0, 0, 420, 600), new(255, 230, 120)); Fill(c, new(420, 0, 1000, 600), new(150, 220, 160)); }
        ),
        ["gradient"] = (SKColors.Black, c =>
        {
            using var paint = new SKPaint { Shader = SKShader.CreateLinearGradient(new(0, 0), new(0, 600), [new(255, 255, 255), new(150, 190, 240)], SKShaderTileMode.Clamp) };
            c.DrawRect(0, 0, 1000, 600, paint);
        }
        ),
        ["gradient across"] = (SKColors.White, c =>
        {
            using var paint = new SKPaint { Shader = SKShader.CreateLinearGradient(new(0, 0), new(1000, 0), [new(20, 40, 120), new(60, 160, 150)], SKShaderTileMode.Clamp) };
            c.DrawRect(0, 0, 1000, 600, paint);
        }
        ),
        ["small on a gradient"] = (SKColors.Black, c =>
        {
            using var paint = new SKPaint { Shader = SKShader.CreateLinearGradient(new(150, 0), new(450, 0), [new(255, 255, 255), new(240, 120, 90)], SKShaderTileMode.Clamp) };
            c.DrawRect(0, 0, 1000, 600, paint);
        }
        ),
        ["glossy button"] = (SKColors.Black, c =>
        {
            using var paint = new SKPaint { Shader = SKShader.CreateLinearGradient(new(0, 200), new(0, 340), [new(255, 235, 200), new(250, 160, 60), new(255, 235, 200)], SKShaderTileMode.Clamp) };
            c.DrawRect(0, 0, 1000, 600, paint);
        }
        ),
        ["tight border"] = (SKColors.Black, c =>
        {
            using var paint = new SKPaint { Color = SKColors.Black, IsStroke = true, StrokeWidth = 4 };
            c.DrawRect(new(185, 228, 660, 316), paint);
        }
        ),
    };

    [Theory]
    [InlineData("white")]
    [InlineData("coloured cell")]
    [InlineData("two colours")]
    [InlineData("gradient")]
    [InlineData("gradient across")]
    [InlineData("small on a gradient")] // thin letters: here a shade of the background is the most common colour
    [InlineData("glossy button")]
    [InlineData("tight border")]
    public async Task Erases_the_old_letters_and_keeps_what_is_behind_them(string name)
    {
        var (color, draw) = Backgrounds[name];
        string input = Samples.Picture(_folder, draw, color, out var ink, name.StartsWith("small") ? 34 : 80);
        AnswerPicture(ink, "OK");
        var result = await Translate(input);
        // An even gradient is as safe as one colour. Anything less regular should be looked at.
        Assert.Equal(name == "glossy button", result.Warnings.Any(w => w.Contains("busy picture")));
        var word = Assert.Single(Words(Out));
        Assert.Equal("OK", word.Text);
        var (r, g, b) = word.Letters[0].Color!.ToRGBValues();
        Assert.InRange((double)(r + g + b) / 3, color == SKColors.White ? 0.9 : 0, color == SKColors.White ? 1 : 0.1);

        // "OK" is shorter than "WARNING". Right of it the page has to look as if there never was any text.
        using var expected = new SKBitmap(1000, 600);
        using (var c = new SKCanvas(expected)) { c.Clear(SKColors.White); draw(c); }
        using var page = Render(Out);
        float scale = page.Width / 1000f;
        int wrong = 0, all = 0;
        for (int y = (int)((ink.Top - 25) * scale); y < (ink.Bottom + 25) * scale; y++)
            for (int x = (int)word.BoundingBox.Right + 4; x < (ink.Right + 40) * scale; x++, all++)
            {
                // Edges are drawn softly, so the nearest pixels count too.
                int cx = (int)(x / scale), cy = (int)(y / scale);
                if (!Enumerable.Range(-2, 5).Any(dy => Enumerable.Range(-2, 5).Any(dx => Raster.Distance(expected.GetPixel(cx + dx, cy + dy), page.GetPixel(x, y)) < 60))) wrong++;
            }
        Assert.InRange(wrong / (double)all, 0, 0.02); // where two colours meet, the edge can be a little ragged
        if (name == "tight border")
            foreach (float y in new[] { 228, 316 })
                Assert.All(Enumerable.Range(200, 440), x => Assert.Contains(Enumerable.Range(-1, 3), d => page.GetPixel((int)(x * scale), (int)(y * scale) + d).Red < 140));
    }

    [Fact]
    public async Task Warns_about_text_on_a_photo()
    {
        var random = new Random(1);
        string input = Samples.Picture(_folder, c =>
        {
            for (int y = 0; y < 600; y += 12)
                for (int x = 0; x < 1000; x += 12)
                    Fill(c, new(x, y, x + 12, y + 12), new((byte)random.Next(90, 256), (byte)random.Next(90, 256), (byte)random.Next(90, 256)));
        }, SKColors.Black, out var ink);
        AnswerPicture(ink, "OK");
        var result = await Translate(input);
        Assert.Contains(result.Warnings, w => w.Contains("busy picture"));
        Assert.Contains("OK", Pages(Out)[0]);
        // Right of the shorter new text the photo is still there, without a plate over it.
        using var page = Render(Out);
        float scale = page.Width / 1000f;
        int dark = 0, all = 0;
        var colors = new HashSet<int>();
        for (int y = (int)(ink.Top * scale); y < ink.Bottom * scale; y++)
            for (int x = (int)Words(Out)[0].BoundingBox.Right + 4; x < ink.Right * scale; x++, all++)
            {
                var c = page.GetPixel(x, y);
                if (c.Red < 60 && c.Green < 60 && c.Blue < 60) dark++;
                colors.Add((c.Red >> 5) << 6 | (c.Green >> 5) << 3 | c.Blue >> 5);
            }
        Assert.InRange(dark / (double)all, 0, 0.02);
        Assert.True(colors.Count > 20);
    }

    [Fact]
    public async Task Reports_a_text_that_is_not_where_the_model_says()
    {
        string input = Samples.Picture(_folder, out _);
        AnswerPicture(new(50, 450, 300, 520), "ATTENTION");
        var result = await Translate(input);
        Assert.Contains(result.Warnings, w => w.Contains("not found"));
        Assert.Equal("", Pages(Out)[0]);
    }
}
