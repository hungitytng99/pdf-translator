using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

#pragma warning disable OPENAI001 // the library marks its part for the Responses API as "may still change"

namespace PdfTranslator;

/// <summary>GPT models through OpenAI's Responses API, and its Batch API for requests that can wait.</summary>
public static class OpenAIProvider
{
    public static ProviderInfo Info { get; } = new(["openai", "chatgpt", "gpt"], "gpt-6.2-sol", "OPENAI_API_KEY", ["gpt-", "o3", "o4"], Create);

    /// Fits the smallest limits in OpenAI's image guide, so a picture is not shrunk and the pixel positions are right.
    internal static readonly ImageLimits Limits = new(32, 2048, 2500);

    static IModelProvider Create(ProviderSettings s)
    {
        var options = new ResponsesClientOptions { NetworkTimeout = TimeSpan.FromMinutes(10), RetryPolicy = new ClientRetryPolicy(6) };
        if (s.BaseUrl != null) options.Endpoint = new Uri(s.BaseUrl);
        var client = new ResponsesClient(new ApiKeyCredential(s.ApiKey), options).AsIChatClient(s.Model);
        var single = new ChatClientProvider(client, s.Model, Limits, configure: o =>
        {
            o.Reasoning = new() { Effort = ReasoningEffort.Medium };
            o.AdditionalProperties = new() { ["strict"] = true };
            o.RawRepresentationFactory = _ => new CreateResponseOptions { StoredOutputEnabled = false }; // OpenAI keeps replies for later use otherwise
        }, repair: update =>
        {
            // Without this a reply that was cut off or blocked looks like a complete one that cost nothing.
            if (update.RawRepresentation is not StreamingResponseIncompleteUpdate { Response: { } response }) return;
            update.FinishReason = new ChatFinishReason(response.IncompleteStatusDetails?.Reason?.ToString() ?? "incomplete");
            if (response.Usage is { } u)
                update.Contents.Add(new UsageContent(new() { InputTokenCount = u.InputTokenCount, OutputTokenCount = u.OutputTokenCount, TotalTokenCount = u.TotalTokenCount }));
        });
        return new OpenAIBatchProvider(single, new HttpClient { Timeout = TimeSpan.FromMinutes(10) }, (s.BaseUrl ?? "https://api.openai.com/v1").TrimEnd('/'), s.ApiKey);
    }
}
