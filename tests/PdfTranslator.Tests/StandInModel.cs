using System.Text.Json;
using System.Text.RegularExpressions;

namespace PdfTranslator.Tests;

/// A model that needs no API: it answers every line by a rule, so a whole document can be run for nothing.
/// Every line comes back as a block of its own, aligned left: the tests that use it must not judge alignment.
sealed partial class StandInModel(StandInModel.Rule rule, IReadOnlyList<string>? sentences = null) : IModelProvider
{
    public enum Rule
    {
        /// Every line comes back as it was: the result must look like the document.
        Unchanged,
        /// Every word gets accents and every third word comes twice: no word stays, and the text is about a third longer.
        Longer,
        /// "Sentence 07: ..." becomes the seventh of the given sentences. All other lines are kept.
        Sentences,
    }

    public string Model => "stand-in";
    public ImageLimits Images { get; } = new(28, 2576, 4784);
    public BoxFormat Boxes => BoxFormat.Pixels;

    /// Requests that the model declines, by their name ("page-002-text").
    public Func<string, bool> Refuses { get; set; } = _ => false;

    [GeneratedRegex(@"^(\d+) \[[-\d,]+\](?: turned -?[\d.]+)? s\d+ (.*)$", RegexOptions.Multiline)] private static partial Regex Row();
    [GeneratedRegex(@"<f(\d+)>.*?</f\1>")] private static partial Regex Formula();
    [GeneratedRegex(@"(?<![<\w/])\p{L}{2,}(?![\w>])")] private static partial Regex Word();
    [GeneratedRegex(@"^Sentence (\d+):")] private static partial Regex Numbered();

    public Task<ModelReply> AskAsync(ModelRequest request, Action started, CancellationToken ct)
    {
        started();
        return Task.FromResult(Refuses(request.Name)
            ? new ModelReply("", ReplyEnd.Failed, "refusal", [])
            : new ModelReply(JsonSerializer.Serialize(Answer(request)), ReplyEnd.Complete, "end_turn", []));
    }

    object Answer(ModelRequest request)
    {
        if (request.Name == "terms") return new { terms = Array.Empty<object>(), labels = Array.Empty<object>() };
        if (request.Name == "titles") return new { titles = Array.Empty<object>() };
        if (request.Name.Contains("-image")) return new { items = Array.Empty<object>() };

        var lines = Row().Matches(request.Prompt).Select(m => (Id: int.Parse(m.Groups[1].Value), Text: m.Groups[2].Value.TrimEnd('\r'))).ToList();
        string? New(string text) => rule switch
        {
            Rule.Sentences => Numbered().Match(text) is { Success: true } m ? sentences![int.Parse(m.Groups[1].Value) - 1] : null,
            _ when !text.Any(char.IsLetter) => null,
            Rule.Unchanged => Formula().Replace(text, "<f$1/>"),
            _ => Longer(text),
        };
        var set = lines.Select(l => (l.Id, Text: New(l.Text))).ToList();
        return new
        {
            keep = set.Where(l => l.Text is null).Select(l => l.Id),
            blocks = set.Where(l => l.Text is not null).Select(l => new { l = new[] { l.Id }, a = "l", t = l.Text }),
        };
    }

    /// The letters that <see cref="Longer"/> changes. A word without one of them comes back as it was.
    public const string Changed = "aeiouyAEIOU";

    public static string Longer(string text)
    {
        int n = 0;
        return Word().Replace(Formula().Replace(text, "<f$1/>"), m => ++n % 3 == 0 ? Accent(m.Value) + " " + Accent(m.Value) : Accent(m.Value));
        static string Accent(string word) => string.Concat(word.Select(c => c switch
        {
            'a' => 'á',
            'e' => 'é',
            'i' => 'í',
            'o' => 'ö',
            'u' => 'ü',
            'y' => 'ý',
            'A' => 'Å',
            'E' => 'É',
            'I' => 'Í',
            'O' => 'Ø',
            'U' => 'Ü',
            _ => c,
        }));
    }
}
