using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;

namespace PdfTranslator.Tests;

/// Batches are paid for when they are sent, so none may get lost.
public sealed class BatchTests : DocumentTest
{
    [Fact]
    public async Task Batch_gives_the_same_text_at_half_the_price()
    {
        var result = await Translate(Samples.Pdf(_folder), o => o.Batch = true);
        Assert.Contains("Consignes de sécurité", Pages(Out)[0]);
        var batched = _models.Requests.Where(r => r.Batched).ToList();
        Assert.NotEmpty(batched);
        Assert.All(batched, r => Assert.False(r.Body.TryGetProperty("fallbacks", out _))); // the API declines a batch that has them
        Assert.All(result.Usage.Calls.Where(c => c.Batch), c => Assert.Equal((c with { Batch = false }).CostUsd / 2, c.CostUsd));
        Assert.Contains(result.Usage.Calls, c => c.Batch);
    }

    /// Sends a batch and stops while it is still working.
    async Task Interrupt(string input)
    {
        _models.BatchDelay = int.MaxValue;
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Translate(input, o =>
        {
            o.Batch = true;
            var log = o.Log!;
            o.Log = s => { log(s); if (s.Contains("as a batch")) stop.Cancel(); };
        }, stop.Token));
        Assert.Equal(1, _models.BatchesSent);
        Assert.True(File.Exists(Path.Combine(Out + ".cache", "batches.json")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Picks_up_a_batch_after_an_interruption(bool batch)
    {
        string input = Samples.Pdf(_folder);
        await Interrupt(input);
        _models.BatchDelay = batch ? 2 : 0;
        var result = await Translate(input, o => o.Batch = batch);
        Assert.Contains("Consignes de sécurité", Pages(Out)[0]);
        Assert.Equal(1, _models.BatchesSent);
        Assert.All(result.Usage.Calls, c => Assert.True(c.Batch));
        Assert.Equal(["msgbatch_1"], _models.BatchesDeleted);
        Assert.False(File.Exists(Path.Combine(Out + ".cache", "batches.json")));
    }

    [Fact]
    public async Task Tells_that_a_batch_is_still_running_when_the_option_is_left_out()
    {
        string input = Samples.Pdf(_folder);
        await Interrupt(input);
        await Translate(input);
        Assert.Contains(_log, s => s.Contains("already paid for") && s.Contains("msgbatch_1"));
        Assert.Empty(_models.BatchesDeleted);
        Assert.Contains("msgbatch_1", File.ReadAllText(Path.Combine(Out + ".cache", "batches.json"))); // can still be fetched later
    }

    [Fact]
    public async Task Goes_on_when_an_old_batch_no_longer_exists()
    {
        string input = Samples.Pdf(_folder);
        await Interrupt(input);
        _models.ForgetBatches();
        _models.BatchDelay = 0;
        await Translate(input, o => o.Batch = true);
        Assert.Equal(2, _models.BatchesSent);
        Assert.Contains("Consignes de sécurité", Pages(Out)[0]);
        Assert.False(File.Exists(Path.Combine(Out + ".cache", "batches.json")));
    }

    [Fact]
    public async Task Asks_again_at_the_normal_price_for_what_a_batch_failed()
    {
        _models.BatchFails = id => id.StartsWith("page-001");
        var result = await Translate(Samples.Pdf(_folder), o => o.Batch = true);
        Assert.Contains("Consignes de sécurité", Pages(Out)[0]);
        Assert.Contains("Plan d'entretien", Pages(Out)[1]);
        Assert.Contains(result.Usage.Calls, c => c.Name.StartsWith("page-001") && !c.Batch);
        Assert.Contains(result.Usage.Calls, c => c.Name.StartsWith("page-002") && c.Batch);
        Assert.Contains(_log, s => s.Contains("failed and are sent again"));
    }

    /// A provider with batches that takes only one request at a time.
    sealed class SmallBatches : IBatchProvider
    {
        public readonly List<IReadOnlyList<ModelRequest>> Sent = [];
        public string Model => "word-list";
        public ImageLimits Images { get; } = new(1, 1000, 1_000_000);
        public BoxFormat Boxes => BoxFormat.Pixels;
        public long MaxBatchBytes => 1;

        public Task<ModelReply> AskAsync(ModelRequest request, Action started, CancellationToken ct) =>
            throw new InvalidOperationException($"{request.Name} should be in a batch");

        public Task<string> CreateBatchAsync(IReadOnlyList<ModelRequest> requests, CancellationToken ct)
        {
            Sent.Add(requests);
            return Task.FromResult($"{Sent.Count - 1}");
        }

        public Task<BatchState?> GetBatchAsync(string id, CancellationToken ct) => Task.FromResult<BatchState?>(new(true, DateTimeOffset.UtcNow));

        public async IAsyncEnumerable<(string RequestId, ModelReply? Reply)> ReadBatchAsync(string id, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            foreach (var r in Sent[int.Parse(id)])
                yield return (r.Id, new(JsonSerializer.Serialize(FakeModels.Translate(FakeModels.Lines(r.Prompt))), ReplyEnd.Complete, "done", []));
        }

        public Task DeleteBatchAsync(string id) => throw new TranslationException("not today");
    }

    [Fact]
    public async Task Divides_a_batch_that_is_too_large()
    {
        var provider = new SmallBatches();
        await Translate(Samples.Pdf(_folder), o => { o.CustomProvider = provider; o.Batch = true; });
        Assert.Equal(2, provider.Sent.Count);
        Assert.All(provider.Sent, batch => Assert.Single(batch));
        Assert.Contains("Consignes de sécurité", Pages(Out)[0]);
        Assert.Contains("Plan d'entretien", Pages(Out)[1]);
        Assert.Contains(_log, s => s.Contains("not today")); // the result is there, so a failed clean-up is no error
    }
}
