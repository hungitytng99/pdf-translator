using System.Text.Json;
using Microsoft.Extensions.AI;

namespace PdfTranslator;

/// <summary>
/// Any model that has a client for Microsoft.Extensions.AI, the common .NET interface for language models.
/// OpenAI and Gemini use this, and so can Azure, Amazon Bedrock, Mistral, Ollama and others.
/// </summary>
/// <param name="configure">changes the options of every request, for what is special about a provider</param>
/// <param name="repair">adds what the client of a provider leaves out of an update, like why a reply ended early</param>
/// <param name="describeSchema">also writes the JSON schema into the prompt, for models that do not enforce it</param>
public sealed class ChatClientProvider(IChatClient client, string model, ImageLimits images, BoxFormat boxes = BoxFormat.Pixels,
    Action<ChatOptions>? configure = null, Action<ChatResponseUpdate>? repair = null, bool describeSchema = false) : IModelProvider, IDisposable
{
    public string Model => model;
    public ImageLimits Images => images;
    public BoxFormat Boxes => boxes;

    public async Task<ModelReply> AskAsync(ModelRequest r, Action started, CancellationToken ct)
    {
        var content = new List<AIContent>();
        if (r.Png != null) content.Add(new DataContent(r.Png, "image/png"));
        content.Add(new TextContent(r.Prompt));
        string system = describeSchema ? $"{r.System}\n\nReply with one JSON object and nothing else. It must follow this JSON schema:\n{r.Schema}" : r.System;
        var options = new ChatOptions
        {
            ModelId = model,
            ResponseFormat = ChatResponseFormat.ForJsonSchema(JsonSerializer.Deserialize<JsonElement>(r.Schema), "reply"),
        };
        configure?.Invoke(options);

        var updates = new List<ChatResponseUpdate>();
        try
        {
            await foreach (var update in client.GetStreamingResponseAsync([new(ChatRole.System, system), new(ChatRole.User, content)], options, ct))
            {
                started();
                repair?.Invoke(update);
                updates.Add(update);
            }
        }
        catch (Exception e) when (e is not TranslationException && !ct.IsCancellationRequested) { throw new TranslationException($"{r.Name}: {e.Message}", e); }

        var reply = updates.ToChatResponse();
        string text = reply.Text, reason = reply.FinishReason?.Value ?? "";
        string? error = reply.Messages.SelectMany(m => m.Contents).OfType<ErrorContent>().FirstOrDefault()?.Message;
        bool complete = error is null && text.Length > 0 && (reply.FinishReason is null || reply.FinishReason == ChatFinishReason.Stop);
        var u = reply.Usage;
        long cached = u?.CachedInputTokenCount ?? 0, input = u?.InputTokenCount ?? 0;
        // Some clients leave the thinking tokens out of the output, but they are billed. The total has them.
        long output = Math.Max(u?.OutputTokenCount ?? 0, (u?.TotalTokenCount ?? 0) - input);
        return new(text, complete ? ReplyEnd.Complete : ReplyEnd.Failed, error ?? (text.Length == 0 && reason is "" or "stop" ? "empty reply" : reason),
            u is null ? [] : [new(model, Math.Max(0, input - cached), 0, cached, output)]);
    }

    public void Dispose() => client.Dispose();
}
