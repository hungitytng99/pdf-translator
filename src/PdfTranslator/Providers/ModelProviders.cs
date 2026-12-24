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

    internal static IModelProvider Create(TranslateOptions options)
    {
        static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        string? name = Clean(options.Provider), model = Clean(options.Model), url = Clean(options.BaseUrl);
        var all = All;
        var info = name != null
            ? all.FirstOrDefault(p => p.Names.Contains(name, StringComparer.OrdinalIgnoreCase))
                ?? throw new TranslationException($"Unknown provider '{name}'. Known: {string.Join(", ", all.Select(p => p.Name))}.")
            : model is null ? ClaudeProvider.Info
            : all.FirstOrDefault(p => p.ModelPrefixes.Any(x => model.StartsWith(x, StringComparison.OrdinalIgnoreCase)))
                ?? throw new TranslationException($"Cannot tell which provider has the model '{model}'. Add --provider ({string.Join(", ", all.Select(p => p.Name))}).");

        model ??= info.DefaultModel ?? throw new TranslationException($"Provider '{info.Name}' has no default model. Add --model.");
        if (info.UrlRequired && url is null) throw new TranslationException($"Provider '{info.Name}' needs an address. Add --base-url.");
        if (url != null && !(Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")) throw new TranslationException($"Not a web address: {url}");
        string? key = Clean(options.ApiKey) ?? Clean(Environment.GetEnvironmentVariable(info.KeyVariable));
        if (key is null && info.KeyRequired) throw new TranslationException($"No API key for '{info.Name}'. Set {info.KeyVariable}.");
        return info.Create(new(model, key ?? "none", url, Clean(options.WorkspaceId)));
    }
}
