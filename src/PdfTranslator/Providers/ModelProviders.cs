namespace PdfTranslator;

/// <param name="Names">the name for --provider, then other names it answers to</param>
/// <param name="DefaultModel">null when the user has to choose</param>
/// <param name="KeyVariable">environment variable with the API key</param>
/// <param name="ModelPrefixes">a model that starts like this belongs to this provider, so --provider can be left out</param>
public sealed record ProviderInfo(string[] Names, string? DefaultModel, string KeyVariable, string[] ModelPrefixes, Func<ProviderSettings, IModelProvider> Create)
{
    public string Name => Names[0];
    public bool KeyRequired { get; init; } = true;
    public bool UrlRequired { get; init; }
}

public sealed record ProviderSettings(string Model, string ApiKey, string? BaseUrl, string? WorkspaceId);

/// <summary>All providers that can be chosen by name. A new one needs its own file and one line here, or a call to Register from outside.</summary>
public static class ModelProviders
{
    static readonly List<ProviderInfo> Known = [ClaudeProvider.Info, OpenAIProvider.Info, GeminiProvider.Info, CompatibleProvider.Info];

    public static IReadOnlyList<ProviderInfo> All { get { lock (Known) return Known.ToArray(); } }

    /// <summary>Adds a provider, or replaces the one with the same name.</summary>
    public static void Register(ProviderInfo info)
    {
        lock (Known) { Known.RemoveAll(p => p.Name.Equals(info.Name, StringComparison.OrdinalIgnoreCase)); Known.Add(info); }
    }

    static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    static ProviderInfo? Owner(string model) => All.FirstOrDefault(p => p.ModelPrefixes.Any(x => model.StartsWith(x, StringComparison.OrdinalIgnoreCase)));

    static ProviderInfo Find(string? name, string? model)
    {
        var all = All;
        return name != null
            ? all.FirstOrDefault(p => p.Names.Contains(name, StringComparer.OrdinalIgnoreCase))
                ?? throw new TranslationException($"Unknown provider '{name}'. Known: {string.Join(", ", all.Select(p => p.Name))}.")
            : model is null ? ClaudeProvider.Info
            : Owner(model) ?? throw new TranslationException($"Cannot tell which provider has the model '{model}'. Add --provider ({string.Join(", ", all.Select(p => p.Name))}).");
    }

    internal static IModelProvider Create(TranslateOptions options)
    {
        string? model = Clean(options.Model);
        return Create(Find(Clean(options.Provider), model), model, options, own: true);
    }

    /// The cheaper model that goes first. A model of another provider uses that provider's own key and address.
    internal static IModelProvider CreateCheap(TranslateOptions options)
    {
        string model = Clean(options.CheapModel)!;
        var main = Find(Clean(options.Provider), Clean(options.Model));
        var info = Owner(model) ?? main;
        return Create(info, model, options, own: info.Name == main.Name);
    }

    /// <param name="own">the key, address and workspace in the options are meant for this provider</param>
    static IModelProvider Create(ProviderInfo info, string? model, TranslateOptions options, bool own)
    {
        string? url = own ? Clean(options.BaseUrl) : null;
        model ??= info.DefaultModel ?? throw new TranslationException($"Provider '{info.Name}' has no default model. Add --model.");
        if (info.UrlRequired && url is null) throw new TranslationException($"Provider '{info.Name}' needs an address. Add --base-url.");
        if (url != null && !(Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")) throw new TranslationException($"Not a web address: {url}");
        string? key = (own ? Clean(options.ApiKey) : null) ?? Clean(Environment.GetEnvironmentVariable(info.KeyVariable));
        if (key is null && info.KeyRequired) throw new TranslationException($"No API key for '{info.Name}'. Set {info.KeyVariable}.");
        return info.Create(new(model, key ?? "none", url, own ? Clean(options.WorkspaceId) : null));
    }
}
