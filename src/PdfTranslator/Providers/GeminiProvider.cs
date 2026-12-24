using Google.GenAI;
using Google.GenAI.Types;
using Microsoft.Extensions.AI;

namespace PdfTranslator;

/// <summary>Gemini models through Google's Gemini API, and its batch mode for requests that can wait.</summary>
public static class GeminiProvider
{
    public static ProviderInfo Info { get; } = new(["gemini", "google"], "gemini-4-carbon", "GEMINI_API_KEY", ["gemini-"], Create);

    static IModelProvider Create(ProviderSettings s)
    {
        var http = new HttpOptions { Timeout = 600_000, RetryOptions = new HttpRetryOptions { Attempts = 7 } };
        if (s.BaseUrl != null) http.BaseUrl = s.BaseUrl;
        var client = new Client(vertexAI: false, apiKey: s.ApiKey, httpOptions: http).AsIChatClient(s.Model);
        // Gemini gives positions as thousandths of the picture, so the size of the picture does not matter for them.
        var single = new ChatClientProvider(client, s.Model, new ImageLimits(28, 2576, 4784), BoxFormat.PerThousandYX,
            o => o.Reasoning = new() { Effort = ReasoningEffort.Medium });
        return new GeminiBatchProvider(single, new HttpClient { Timeout = TimeSpan.FromMinutes(10) }, (s.BaseUrl ?? "https://generativelanguage.googleapis.com").TrimEnd('/'), s.ApiKey);
    }
}
