using PDFtoImage;
using SkiaSharp;
using UglyToad.PdfPig.Content;

namespace PdfTranslator.Tests;

/// What all tests that translate a document share: the stand-in for the API, a folder that is deleted afterwards, and ways to look at the result.
public abstract class DocumentTest : IDisposable
{
    internal readonly FakeModels _models = new();
    protected readonly string _folder = Directory.CreateTempSubdirectory("pdf-translator-").FullName;
    protected readonly List<string> _log = [];

    public void Dispose() { _models.Dispose(); Directory.Delete(_folder, true); GC.SuppressFinalize(this); }

    protected string Out => Path.Combine(_folder, "out.pdf");

    protected TranslateOptions Options(Action<TranslateOptions>? change = null)
    {
        var options = new TranslateOptions { ApiKey = "fake-key", BaseUrl = _models.Url, BatchPollSeconds = 1, Log = s => { lock (_log) _log.Add(s); } };
        change?.Invoke(options);
        return options;
    }

    protected Task<TranslationResult> Translate(string input, Action<TranslateOptions>? change = null, CancellationToken ct = default) =>
        new DocumentTranslator(Options(change)).TranslateAsync(input, "French", Out, ct);

    /// One reply for the text in a sample picture.
    internal void AnswerPicture(SKRectI ink, string translation) => _models.Reply = r =>
    {
        if (r.Kind != "image") return null;
        // The page may be drawn at another size than the file: the prompt gives the size.
        float k = int.Parse(System.Text.RegularExpressions.Regex.Match(r.Prompt, @"This (\d+)x(\d+) px").Groups[1].Value) / 1000f;
        int[] box = [(int)(ink.Left * k), (int)(ink.Top * k), (int)(ink.Right * k), (int)(ink.Bottom * k)];
        return new { items = new[] { new { b = new[] { box }, s = "WARNING", t = translation, a = "l", w = true } } };
    };

    protected static List<Word> Words(string path, int page = 1)
    {
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(path);
        return pdf.GetPage(page).GetWords().ToList();
    }

    protected static List<string> Pages(string path)
    {
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(path);
        return pdf.GetPages().Select(p => string.Join(' ', p.GetWords().Select(w => w.Text))).ToList();
    }

    protected static Word Find(string path, string word, int page = 1) => Words(path, page).First(w => w.Text == word);

    /// The word starts where the other one started.
    protected static void AssertSamePlace(Word expected, Word actual, double tolerance = 3)
    {
        var (a, b) = (expected.Letters[0].StartBaseLine, actual.Letters[0].StartBaseLine);
        Xunit.Assert.InRange(b.X - a.X, -tolerance, tolerance);
        Xunit.Assert.InRange(b.Y - a.Y, -tolerance, tolerance);
    }

    protected static SKBitmap Render(string path, int page = 0)
    {
        using var file = File.OpenRead(path);
#pragma warning disable CA1416 // the tests run on desktop systems only
        return Conversion.ToImage(file, page: page, options: new RenderOptions(Dpi: 72));
#pragma warning restore CA1416
    }
}
