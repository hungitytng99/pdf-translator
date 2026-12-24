using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;

namespace PdfTranslator;

/// <summary>
/// Every service with an OpenAI-compatible Chat Completions address: Ollama, LM Studio, vLLM, OpenRouter, DeepSeek and many more.
/// They differ in what they support, so nothing beyond the basics is sent and the schema is also written into the prompt.
/// </summary>
public static class CompatibleProvider
{
    public static ProviderInfo Info { get; } = new(["compatible"], null, "COMPATIBLE_API_KEY", [], Create) { KeyRequired = false, UrlRequired = true };

    static IModelProvider Create(ProviderSettings s)
    {
        var options = new OpenAIClientOptions { Endpoint = new Uri(s.BaseUrl!), NetworkTimeout = TimeSpan.FromMinutes(10), RetryPolicy = new ClientRetryPolicy(6) };
        return new ChatClientProvider(new ChatClient(s.Model, new ApiKeyCredential(s.ApiKey), options).AsIChatClient(), s.Model, OpenAIProvider.Limits, describeSchema: true);
    }
}
