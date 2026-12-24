using System.Collections.Concurrent;
using System.Text.Json;

namespace PdfTranslator;

/// <summary>
/// Batches: half the price, usually done within an hour, at most a day. All first requests of a document go out together.
/// The batch ids are kept next to the cached replies, so a run that was interrupted picks up what is already paid for.
/// </summary>
/// <param name="provider">null when the provider has no batches</param>
sealed class BatchJobs(IBatchProvider? provider, bool enabled, string cacheDir, int pollSeconds, Action<string>? log)
{
    readonly string _file = Path.Combine(cacheDir, "batches.json");
    readonly ConcurrentDictionary<string, ModelReply> _results = new();
    readonly ConcurrentQueue<(ModelRequest Request, TaskCompletionSource<ModelReply?> Done)> _waiting = new();
    readonly List<string> _finished = [];
    int _open; // pages that may still add requests

    /// Fetches the results of an earlier, interrupted run.
    public async Task ResumeAsync(CancellationToken ct)
    {
        if (provider is null || !File.Exists(_file)) return;
        foreach (string id in JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(_file, ct))!)
        {
            if (await provider.GetBatchAsync(id, ct) is not { } state) { _finished.Add(id); continue; }
            if (!enabled && !state.Ended)
            {
                log?.Invoke($"An earlier batch is still running and already paid for. Stop now and add --batch to wait for it: {id}");
                continue;
            }
            await CollectAsync(provider, id, ct);
        }
    }

    public void Expect(int pages) => _open = enabled ? pages : 0;

    /// Null when the request has to be sent the normal way.
    public Task<ModelReply?> AskAsync(ModelRequest request, CancellationToken ct)
    {
        if (_results.TryRemove(request.Id, out var ready)) return Task.FromResult<ModelReply?>(ready);
        if (Volatile.Read(ref _open) <= 0) return Task.FromResult<ModelReply?>(null);
        var done = new TaskCompletionSource<ModelReply?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting.Enqueue((request, done));
        return done.Task.WaitAsync(ct);
    }

    /// One page has added all its requests. The last one sends the batch.
    public async Task PageReadyAsync(CancellationToken ct)
    {
        if (!enabled || provider is null || Interlocked.Decrement(ref _open) != 0 || _waiting.IsEmpty) return;
        var all = _waiting.ToList();
        try
        {
            var groups = new List<List<ModelRequest>> { new() };
            long size = 0;
            foreach (var (request, _) in all)
            {
                // At most: base64 adds a third, and JSON can write a letter with six characters.
                long bytes = (request.Png?.LongLength ?? 0) * 4 / 3 + 6L * (request.System.Length + request.Prompt.Length + request.Schema.Length) + 2000;
                if (size + bytes > provider.MaxBatchBytes && groups[^1].Count > 0) { groups.Add([]); size = 0; }
                groups[^1].Add(request);
                size += bytes;
            }
            var ids = new List<string>();
            foreach (var group in groups)
            {
                ids.Add(await provider.CreateBatchAsync(group, ct));
                Directory.CreateDirectory(cacheDir);
                await File.WriteAllTextAsync(_file, JsonSerializer.Serialize(_finished.Concat(ids)), CancellationToken.None);
            }
            log?.Invoke($"Sent {all.Count} requests as a batch. It takes from a few minutes to an hour, rarely up to a day. You can stop here: the same command picks up the result later.");
            foreach (string id in ids) await CollectAsync(provider, id, ct);
            foreach (var (request, done) in all) done.TrySetResult(_results.TryRemove(request.Id, out var m) ? m : null);
        }
        catch (Exception e)
        {
            foreach (var (_, done) in all) done.TrySetException(e);
            throw;
        }
    }

    async Task CollectAsync(IBatchProvider from, string id, CancellationToken ct)
    {
        // There is no progress to report: all results come at once. The time shows that it is still waiting.
        for (int shown = 0; ;)
        {
            var batch = await from.GetBatchAsync(id, ct) ?? throw new TranslationException($"The batch {id} no longer exists.");
            if (batch.Ended) break;
            int minutes = Math.Max(0, (int)(DateTimeOffset.UtcNow - batch.Created).TotalMinutes);
            if (minutes > shown)
            {
                log?.Invoke($"Batch: working for {minutes} min. All pages come at once, there is no count in between.");
                shown = minutes;
            }
            await Task.Delay(TimeSpan.FromSeconds(pollSeconds), ct);
        }
        int failed = 0;
        await foreach (var (request, reply) in from.ReadBatchAsync(id, ct))
            if (reply != null) _results[request] = reply;
            else failed++;
        if (failed > 0) log?.Invoke($"{failed} request(s) of the batch failed and are sent again at the normal price.");
        _finished.Add(id);
    }

    /// Every reply is in the cache on disk now, so the copy at the provider can go.
    public async Task CleanUpAsync()
    {
        if (provider is null || _finished.Count == 0) return;
        var left = File.Exists(_file) ? JsonSerializer.Deserialize<List<string>>(await File.ReadAllTextAsync(_file))! : [];
        foreach (string id in _finished)
        {
            try { await provider.DeleteBatchAsync(id); }
            catch (TranslationException e) { log?.Invoke($"Could not delete the results of batch {id} at the provider. They expire by themselves: {e.Message}"); }
            left.Remove(id);
        }
        if (left.Count == 0) File.Delete(_file);
        else await File.WriteAllTextAsync(_file, JsonSerializer.Serialize(left));
    }
}
