namespace PdfTranslator;

/// <summary>
/// The only thing the translator knows about a language model: a prompt with an optional picture goes in, JSON comes out.
/// To support another company, implement this, or wrap any Microsoft.Extensions.AI client in <see cref="ChatClientProvider"/>.
/// </summary>
public interface IModelProvider
{
    /// <summary>The model id, as shown to the user and used for the price.</summary>
    string Model { get; }
    ImageLimits Images { get; }
    BoxFormat Boxes { get; }

    /// <param name="started">call it when the reply starts. The first request of each kind goes ahead of the others, so that they can use its prompt cache</param>
    /// <exception cref="TranslationException">the request could not be answered, after the retries for rate limits and server errors</exception>
    Task<ModelReply> AskAsync(ModelRequest request, Action started, CancellationToken ct);
}

/// <param name="Id">unique for this request in the document, stable over runs: letters, digits, - and _</param>
/// <param name="Name">for messages, like "page-003-text"</param>
/// <param name="Png">picture that goes before the prompt</param>
/// <param name="Schema">JSON schema of the reply. All properties are required and no others are allowed</param>
public sealed record ModelRequest(string Id, string Name, string System, string Prompt, byte[]? Png, string Schema);

/// <param name="Reason">the provider's own word for the end of the reply</param>
/// <param name="Usage">one entry for each model that worked on it. Fill it for failed replies too: they are often billed</param>
public sealed record ModelReply(string Text, ReplyEnd End, string Reason, IReadOnlyList<ModelUsage> Usage);

/// <param name="Input">without the tokens that were written to or read from a prompt cache</param>
public sealed record ModelUsage(string Model, long Input, long CacheWrite, long CacheRead, long Output);

/// <summary>Retry: the same request can succeed when it is sent again.</summary>
public enum ReplyEnd { Complete, Retry, Failed }

/// <summary>The largest picture the model reads without shrinking it. It counts squares of Patch pixels.</summary>
public sealed record ImageLimits(int Patch, int MaxEdge, int MaxPatches)
{
    public bool Fits(int width, int height)
    {
        int cols = (width + Patch - 1) / Patch, rows = (height + Patch - 1) / Patch;
        return Math.Max(cols, rows) * Patch <= MaxEdge && cols * rows <= MaxPatches;
    }
}

/// <summary>How the model gives a position in a picture.</summary>
public enum BoxFormat
{
    /// <summary>[x1, y1, x2, y2] in pixels of the picture</summary>
    Pixels,
    /// <summary>[y1, x1, y2, x2] from 0 to 1000, whatever the size of the picture</summary>
    PerThousandYX,
}

/// <summary>A provider that can also answer many requests later, for less money.</summary>
public interface IBatchProvider : IModelProvider
{
    long MaxBatchBytes { get; }
    /// <returns>the id of the batch</returns>
    Task<string> CreateBatchAsync(IReadOnlyList<ModelRequest> requests, CancellationToken ct);
    /// <returns>null when the provider does not know this batch any more</returns>
    Task<BatchState?> GetBatchAsync(string id, CancellationToken ct);
    /// <summary>One entry per request. The reply is null when that request failed.</summary>
    IAsyncEnumerable<(string RequestId, ModelReply? Reply)> ReadBatchAsync(string id, CancellationToken ct);
    /// <summary>Removes the results at the provider. Does nothing when they are gone already.</summary>
    Task DeleteBatchAsync(string id);
}

public sealed record BatchState(bool Ended, DateTimeOffset Created);
