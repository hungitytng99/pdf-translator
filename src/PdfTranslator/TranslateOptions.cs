namespace PdfTranslator;

public enum OcrMode { Auto, Always, Never }
public sealed class TranslationException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// The model answered, but with nothing that can be used: it declined, was cut off or kept breaking the agreed form.
    /// That costs one page, not the document.
    internal bool FromReply { get; init; }
}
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
    /// <summary>
    /// A cheaper model that goes first. It says whether the picture of a page has text to translate at all, and it translates the text of a page.
    /// The main model reads the pictures that have text, and translates again what does not pass the checks: lines left out, changed numbers, a reply that cannot be used.
    /// It can belong to another provider; its key then comes from that provider's environment variable. Not together with Batch.
    /// </summary>
    public string? CheapModel { get; set; }
    /// <summary>
    /// A file that keeps translations by the exact text they translate. Text that is in it is not sent to the model again:
    /// on a later page, in a later run, or in the next version of the document. Made when it is not there, and it grows with every run.
    /// It only serves the language, model and glossary it was filled with. One line is one block of text, and it can be edited by hand.
    /// </summary>
    public string? Memory { get; set; }
    /// Your own provider for the cheaper model. Takes the place of CheapModel.
    public IModelProvider? CustomCheapProvider { get; set; }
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
