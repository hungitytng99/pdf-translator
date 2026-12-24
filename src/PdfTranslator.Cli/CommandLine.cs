namespace PdfTranslator.Cli;

/// <summary>A mistake in the command, explained to the user.</summary>
sealed class CommandLineException(string message) : Exception(message);

/// <summary>What the user typed. A new option needs a line in Help and one in Parse.</summary>
sealed record CommandLine(string Input, string Language, string Output, TranslateOptions Options)
{
    public const string Help = """
        Usage: pdf-translator <input.pdf|png|jpg> <target language> [output.pdf] [options]

          --source <language>   only translate text in this language, leave the rest untouched
          --glossary <file>     one "term = translation" per line
          --terms auto|off      collect recurring terms first, so every page uses the same words (default: auto)
          --ocr auto|always|never   read text inside images (default: auto)
          --provider <name>     claude (default), openai, gemini or compatible (needs --base-url and --model)
          --model <id>          default: claude-opus-5-6, gpt-6.2-sol or gemini-4-carbon
          --base-url <address>  address of an OpenAI-compatible API, like http://localhost:11434/v1
          --cheap-model <id>    a cheaper model that goes first; the main model does what it cannot (not with --batch)
          --memory <file>       keep translations in this file and do not pay again for text that is in it
          --pages 1,3-5         translate only these pages
          --batch               half the price, but the result takes up to an hour, in rare cases a day (Claude, OpenAI, Gemini)
          --parallel <n>        calls at the same time (default: 12)

        Environment: ANTHROPIC_API_KEY, OPENAI_API_KEY, GEMINI_API_KEY or COMPATIBLE_API_KEY, for the provider you use,
                     ANTHROPIC_WORKSPACE_ID (wrkspc_..., required for organization-wide keys),
                     PDF_PASSWORD (owner password of a PDF that is protected against changes)
        """;

    public static CommandLine Parse(string[] args)
    {
        var files = new List<string>();
        var options = new TranslateOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string name = args[i];
            if (!name.StartsWith("--")) { files.Add(name); continue; }
            if (name == "--batch") { options.Batch = true; continue; }
            if (i + 1 >= args.Length) throw new CommandLineException($"Missing value for {name}");
            string value = args[++i];
            switch (name)
            {
                case "--source": options.SourceLanguage = value; break;
                case "--glossary": options.Glossary = File.Exists(value) ? File.ReadAllText(value) : throw new CommandLineException($"File not found: {value}"); break;
                case "--terms": options.AutoTerms = OneOf(name, value, "auto", "off") == "auto"; break;
                case "--ocr": options.Ocr = Enum.Parse<OcrMode>(OneOf(name, value, "auto", "always", "never"), ignoreCase: true); break;
                case "--provider": options.Provider = value; break;
                case "--model": options.Model = value; break;
                case "--base-url": options.BaseUrl = value; break;
                case "--cheap-model": options.CheapModel = value; break;
                case "--memory": options.Memory = value; break;
                case "--parallel": options.Parallelism = Number(name, value); break;
                case "--pages": options.Pages = Pages(name, value); break;
                default: throw new CommandLineException($"Unknown option {name}");
            }
        }
        if (files.Count is < 2 or > 3) throw new CommandLineException("Give a file, a language and, if you like, an output file");
        string output = files.Count > 2 ? files[2]
            : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(files[0]))!, $"{Path.GetFileNameWithoutExtension(files[0])}.{files[1]}.pdf");
        return new(files[0], files[1], output, options);
    }

    static string OneOf(string name, string value, params string[] allowed) =>
        allowed.Contains(value.ToLowerInvariant()) ? value.ToLowerInvariant() : throw new CommandLineException($"{name} takes {string.Join(", ", allowed)}, not '{value}'");

    static int Number(string name, string value) =>
        int.TryParse(value, out int n) && n > 0 ? n : throw new CommandLineException($"{name} takes a number from 1, not '{value}'");

    /// "1,3-5"
    static HashSet<int> Pages(string name, string value)
    {
        var pages = new HashSet<int>();
        foreach (string part in value.Split(','))
        {
            var ends = part.Split('-');
            int from = Number(name, ends[0]), to = Number(name, ends[^1]);
            if (ends.Length > 2 || to < from) throw new CommandLineException($"{name} takes pages like 1,3-5, not '{value}'");
            pages.UnionWith(Enumerable.Range(from, to - from + 1));
        }
        return pages;
    }
}
