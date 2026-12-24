using System.Globalization;
using PdfTranslator;

CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture; // same number format on every machine

if (args.Length < 2 || args.Contains("--help"))
{
    Console.WriteLine("""
        Usage: pdf-translator <input.pdf|png|jpg> <target language> [output.pdf] [options]

          --source <language>   only translate text in this language, leave the rest untouched
          --glossary <file>     one "term = translation" per line
          --terms auto|off      collect recurring terms first, so every page uses the same words (default: auto)
          --ocr auto|always|never   read text inside images (default: auto)
          --provider <name>     claude (default), openai, gemini or compatible (needs --base-url and --model)
          --model <id>          default: claude-opus-5-6, gpt-6.2-sol or gemini-4-carbon
          --base-url <address>  address of an OpenAI-compatible API, like http://localhost:11434/v1
          --pages 1,3-5         translate only these pages
          --batch               Claude only: half the price, but the result takes up to an hour, in rare cases a day
          --parallel <n>        calls at the same time (default: 12)

        Environment: ANTHROPIC_API_KEY, OPENAI_API_KEY, GEMINI_API_KEY or COMPATIBLE_API_KEY, for the provider you use,
                     ANTHROPIC_WORKSPACE_ID (wrkspc_..., required for organization-wide keys),
                     PDF_PASSWORD (owner password of a PDF that is protected against changes)
        """);
    return 2;
}

var positional = new List<string>();
var options = new TranslateOptions();
for (int i = 0; i < args.Length; i++)
{
    if (!args[i].StartsWith("--")) { positional.Add(args[i]); continue; }
    if (args[i] == "--batch") { options.Batch = true; continue; }
    if (i + 1 >= args.Length) { Console.Error.WriteLine($"Missing value for {args[i]}"); return 2; }
    string value = args[++i];
    switch (args[i - 1])
    {
        case "--source": options.SourceLanguage = value; break;
        case "--glossary": options.Glossary = File.ReadAllText(value); break;
        case "--terms": options.AutoTerms = value.ToLowerInvariant() switch { "auto" => true, "off" => false, _ => throw new ArgumentException("--terms takes auto or off") }; break;
        case "--ocr": options.Ocr = Enum.Parse<OcrMode>(value, ignoreCase: true); break;
        case "--provider": options.Provider = value; break;
        case "--model": options.Model = value; break;
        case "--base-url": options.BaseUrl = value; break;
        case "--parallel": options.Parallelism = int.Parse(value); break;
        case "--pages": options.Pages = ParsePages(value); break;
        default: Console.Error.WriteLine($"Unknown option {args[i - 1]}"); return 2;
    }
}

string input = positional[0], language = positional[1];
string output = positional.Count > 2
    ? positional[2]
    : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(input))!, $"{Path.GetFileNameWithoutExtension(input)}.{language}.pdf");

options.Log = Console.WriteLine;
using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };

var translator = new DocumentTranslator(options);
try
{
    var result = await translator.TranslateAsync(input, language, output, cancel.Token);
    Console.WriteLine($"Saved: {result.OutputPath}");
    if (result.Warnings.Count > 0)
    {
        Console.WriteLine($"{result.Warnings.Count} item(s) to review:");
        foreach (var w in result.Warnings) Console.WriteLine("  - " + w);
    }
    return 0;
}
catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled."); return 1; }
catch (Exception e) when (e is TranslationException or IOException or HttpRequestException)
{
    Console.Error.WriteLine("Error: " + e.Message);
    return 1;
}
finally { if (translator.Usage.Steps.Count > 0) Console.WriteLine(translator.Usage); }

static HashSet<int> ParsePages(string spec) => spec.Split(',')
    .Select(p => p.Split('-').Select(int.Parse).ToArray())
    .SelectMany(r => Enumerable.Range(r[0], r[^1] - r[0] + 1)).ToHashSet();
