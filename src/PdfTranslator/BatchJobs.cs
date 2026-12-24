using System.Collections.Concurrent;
using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using Anthropic.Models.Beta.Messages.Batches;

namespace PdfTranslator;

/// <summary>
/// Message batches: half the price, usually done within an hour, at most a day. All first requests of a document go out together.
/// The batch ids are kept next to the cached replies, so a run that was interrupted picks up what is already paid for.
/// </summary>
sealed class BatchJobs(AnthropicClient client, bool enabled, string cacheDir, int pollSeconds, Action<string>? log)
{
    const long MaxBytes = 200_000_000; // the API takes 256 MB per batch
    readonly string _file = Path.Combine(cacheDir, "batches.json");
    readonly ConcurrentDictionary<string, BetaMessage> _results = new();
    readonly ConcurrentQueue<(string Id, Params Request, TaskCompletionSource<BetaMessage?> Done)> _waiting = new();
    readonly List<string> _finished = [];
    int _open; // pages that may still add requests

    /// Fetches the results of an earlier, interrupted run.
    public async Task ResumeAsync(CancellationToken ct)
    {
        if (!File.Exists(_file)) return;
        foreach (string id in JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(_file, ct))!)
        {
            try
            {
                if (!enabled && (await client.Beta.Messages.Batches.Retrieve(id, cancellationToken: ct)).ProcessingStatus.Raw() != "ended")
                {
                    log?.Invoke($"An earlier batch is still running and already paid for. Stop now and add --batch to wait for it: {id}");
                    continue;
                }
                await CollectAsync(id, ct);
            }
            catch (Anthropic.Exceptions.AnthropicNotFoundException) { _finished.Add(id); }
        }
    }

    public void Expect(int pages) => _open = enabled ? pages : 0;

    /// Null when the request has to be sent the normal way.
    public Task<BetaMessage?> AskAsync(string id, Params request, CancellationToken ct)
    {
        if (_results.TryRemove(id, out var ready)) return Task.FromResult<BetaMessage?>(ready);
        if (Volatile.Read(ref _open) <= 0) return Task.FromResult<BetaMessage?>(null);
        var done = new TaskCompletionSource<BetaMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting.Enqueue((id, request, done));
        return done.Task.WaitAsync(ct);
    }

    /// One page has added all its requests. The last one sends the batch.
    public async Task PageReadyAsync(CancellationToken ct)
    {
        if (!enabled || Interlocked.Decrement(ref _open) != 0 || _waiting.IsEmpty) return;
        var all = _waiting.ToList();
        try
        {
            var groups = new List<List<Request>> { new() };
            long size = 0;
            foreach (var (id, request, _) in all)
            {
                long bytes = JsonSerializer.SerializeToUtf8Bytes(request).LongLength;
                if (size + bytes > MaxBytes && groups[^1].Count > 0) { groups.Add([]); size = 0; }
                groups[^1].Add(new() { CustomID = id, Params = request });
                size += bytes;
            }
            var ids = new List<string>();
            foreach (var group in groups)
            {
                var batch = await client.Beta.Messages.Batches.Create(new BatchCreateParams { Requests = group }, ct);
                ids.Add(batch.ID);
                Directory.CreateDirectory(cacheDir);
                await File.WriteAllTextAsync(_file, JsonSerializer.Serialize(_finished.Concat(ids)), CancellationToken.None);
            }
            log?.Invoke($"Sent {all.Count} requests as a batch. It takes from a few minutes to an hour, rarely up to a day. You can stop here: the same command picks up the result later.");
            foreach (string id in ids) await CollectAsync(id, ct);
            foreach (var (id, _, done) in all) done.TrySetResult(_results.TryRemove(id, out var m) ? m : null);
        }
        catch (Exception e)
        {
            foreach (var (_, _, done) in all) done.TrySetException(e);
            throw;
        }
    }

    async Task CollectAsync(string id, CancellationToken ct)
    {
        // Anthropic reports no progress: the counts change only when the whole batch has ended. The time shows that it is still waiting.
        for (int shown = 0; ;)
        {
            var batch = await client.Beta.Messages.Batches.Retrieve(id, cancellationToken: ct);
            if (batch.ProcessingStatus.Raw() == "ended") break;
            int minutes = Math.Max(0, (int)(DateTimeOffset.UtcNow - batch.CreatedAt).TotalMinutes);
            if (minutes > shown)
            {
                log?.Invoke($"Batch: Claude has been working for {minutes} min. All pages come at once, there is no count in between.");
                shown = minutes;
            }
            await Task.Delay(TimeSpan.FromSeconds(pollSeconds), ct);
        }
        int failed = 0;
        await foreach (var r in client.Beta.Messages.Batches.ResultsStreaming(id, cancellationToken: ct))
            if (r.Result.TryPickSucceeded(out var ok)) _results[r.CustomID] = ok.Message;
            else failed++;
        if (failed > 0) log?.Invoke($"{failed} request(s) of the batch failed and are sent again at the normal price.");
        _finished.Add(id);
    }

    /// Every reply is in the cache on disk now, so the copy at Anthropic can go. It would otherwise stay for 29 days.
    public async Task CleanUpAsync()
    {
        if (_finished.Count == 0) return;
        var left = File.Exists(_file) ? JsonSerializer.Deserialize<List<string>>(await File.ReadAllTextAsync(_file))! : [];
        foreach (string id in _finished)
        {
            try { await client.Beta.Messages.Batches.Delete(id); }
            catch (Anthropic.Exceptions.AnthropicNotFoundException) { }
            catch (Exception e) when (e is Anthropic.Exceptions.AnthropicException or HttpRequestException)
            {
                log?.Invoke($"Could not delete batch {id} at Anthropic, it expires by itself after 29 days: {e.Message}");
            }
            left.Remove(id);
        }
        if (left.Count == 0) File.Delete(_file);
        else await File.WriteAllTextAsync(_file, JsonSerializer.Serialize(left));
    }
}
