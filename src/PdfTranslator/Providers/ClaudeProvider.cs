using System.Runtime.CompilerServices;
using System.Text.Json;
using Anthropic;
using Anthropic.Core;
using Anthropic.Exceptions;
using Anthropic.Helpers;
using Anthropic.Models.Beta.Messages;
using Anthropic.Models.Beta.Messages.Batches;

namespace PdfTranslator;

/// <summary>
/// Claude through Anthropic's own library. The common interface of Microsoft.Extensions.AI has no batches, no prompt cache marks
/// and no fallback model, and these make Claude cheaper and a run more reliable.
/// </summary>
public sealed class ClaudeProvider : IBatchProvider
{
    public static ProviderInfo Info { get; } = new(["claude", "anthropic"], "claude-opus-5-6", "ANTHROPIC_API_KEY", ["claude-"], s => new ClaudeProvider(s));

    const int Retries = 6; // 429 and 5xx. Many calls start at once, so the rate limit may ask for a pause.
    const int MaxTokens = 64000;
    readonly AnthropicClient _client;

    public string Model { get; }
    public ImageLimits Images { get; } = new(28, 2576, 4784);
    public BoxFormat Boxes => BoxFormat.Pixels;
    public long MaxBatchBytes => 200_000_000; // the API takes 256 MB per batch

    public ClaudeProvider(ProviderSettings settings)
    {
        Model = settings.Model;
        // Required for an organization-wide key. For a key that belongs to one workspace it is optional and must match.
        string? workspace = settings.WorkspaceId ?? Environment.GetEnvironmentVariable("ANTHROPIC_WORKSPACE_ID")?.Trim();
        var options = new ClientOptions { ApiKey = settings.ApiKey, MaxRetries = Retries };
        if (!string.IsNullOrEmpty(workspace)) options = options with { ExtraHeaders = new Dictionary<string, string> { ["anthropic-workspace-id"] = workspace } };
        if (settings.BaseUrl != null) options = options with { BaseUrl = settings.BaseUrl };
        _client = new AnthropicClient(options);
    }

    static List<BetaTextBlockParam> SystemOf(ModelRequest r) => [new() { Text = r.System, CacheControl = new BetaCacheControlEphemeral() }];

    static BetaOutputConfig OutputOf(ModelRequest r) => new()
    {
        Effort = Effort.Medium,
        Format = new BetaJsonOutputFormat { Schema = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(r.Schema)! },
    };

    static List<BetaMessageParam> MessagesOf(ModelRequest r)
    {
        var content = new List<BetaContentBlockParam>();
        if (r.Png != null) content.Add(new BetaImageBlockParam { Source = new BetaBase64ImageSource { Data = Convert.ToBase64String(r.Png), MediaType = MediaType.ImagePng } });
        content.Add(new BetaTextBlockParam { Text = r.Prompt });
        return [new BetaUserMessageParam { Content = content }];
    }

    public async Task<ModelReply> AskAsync(ModelRequest r, Action started, CancellationToken ct)
    {
        var request = new MessageCreateParams
        {
            Model = Model,
            MaxTokens = MaxTokens,
            // If a safety classifier declines the page, the API retries it on a fallback model.
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            System = SystemOf(r),
            OutputConfig = OutputOf(r),
            Messages = MessagesOf(r),
        };
        try { return Read(await Watch(_client.Beta.Messages.CreateStreaming(request, ct)).Aggregate()); }
        catch (Exception e) when (e is AnthropicException or HttpRequestException) { throw new TranslationException($"{r.Name}: {e.Message}", e); }

        async IAsyncEnumerable<BetaRawMessageStreamEvent> Watch(IAsyncEnumerable<BetaRawMessageStreamEvent> events)
        {
            await foreach (var e in events) { started(); yield return e; }
        }
    }

    static ModelReply Read(BetaMessage message)
    {
        string stop = message.StopReason?.Raw() ?? "";
        return new(message.Content.Select(b => b.Value).OfType<BetaTextBlock>().LastOrDefault()?.Text ?? "",
            stop switch { "end_turn" => ReplyEnd.Complete, "schema_enforcement_failed" => ReplyEnd.Retry, _ => ReplyEnd.Failed }, stop, UsageOf(message));
    }

    // The top-level counts cover only the attempt that answered. When a fallback model ran, "iterations" lists every attempt.
    // A declined attempt is not always billed and the reply does not say so. It is counted, so the estimate errs on the high side.
    static List<ModelUsage> UsageOf(BetaMessage message)
    {
        var all = new List<ModelUsage>();
        foreach (var iteration in message.Usage.Iterations ?? [])
            if (iteration.TryPickBetaMessageIterationUsage(out var m))
                all.Add(new(m.Model?.Raw() ?? message.Model.Raw(), m.InputTokens, m.CacheCreationInputTokens, m.CacheReadInputTokens, m.OutputTokens));
            else if (iteration.TryPickBetaFallbackMessageIterationUsage(out var f))
                all.Add(new(f.Model?.Raw() ?? message.Model.Raw(), f.InputTokens, f.CacheCreationInputTokens, f.CacheReadInputTokens, f.OutputTokens));
        if (all.Count == 0)
            all.Add(new(message.Model.Raw(), message.Usage.InputTokens, message.Usage.CacheCreationInputTokens ?? 0, message.Usage.CacheReadInputTokens ?? 0, message.Usage.OutputTokens));
        return all;
    }

    // Fallback models do not exist in batches. What a batch declines or fails is asked again one by one.
    public async Task<string> CreateBatchAsync(IReadOnlyList<ModelRequest> requests, CancellationToken ct)
    {
        try
        {
            var batch = await _client.Beta.Messages.Batches.Create(new BatchCreateParams
            {
                Requests = requests.Select(r => new Request
                {
                    CustomID = r.Id,
                    Params = new() { Model = Model, MaxTokens = MaxTokens, System = SystemOf(r), OutputConfig = OutputOf(r), Messages = MessagesOf(r) },
                }).ToList(),
            }, ct);
            return batch.ID;
        }
        catch (Exception e) when (e is AnthropicException or HttpRequestException) { throw new TranslationException($"Could not send the batch: {e.Message}", e); }
    }

    public async Task<BatchState?> GetBatchAsync(string id, CancellationToken ct)
    {
        try
        {
            var batch = await _client.Beta.Messages.Batches.Retrieve(id, cancellationToken: ct);
            return new(batch.ProcessingStatus.Raw() == "ended", batch.CreatedAt);
        }
        catch (AnthropicNotFoundException) { return null; }
        catch (Exception e) when (e is AnthropicException or HttpRequestException) { throw new TranslationException($"Batch {id}: {e.Message}", e); }
    }

    public async IAsyncEnumerable<(string RequestId, ModelReply? Reply)> ReadBatchAsync(string id, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var r in _client.Beta.Messages.Batches.ResultsStreaming(id, cancellationToken: ct))
            yield return (r.CustomID, r.Result.TryPickSucceeded(out var ok) ? Read(ok.Message) : null);
    }

    public async Task DeleteBatchAsync(string id)
    {
        try { await _client.Beta.Messages.Batches.Delete(id); }
        catch (AnthropicNotFoundException) { }
        catch (Exception e) when (e is AnthropicException or HttpRequestException) { throw new TranslationException(e.Message, e); }
    }
}
