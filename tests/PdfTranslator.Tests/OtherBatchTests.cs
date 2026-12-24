using Xunit;

namespace PdfTranslator.Tests;

/// The batches of OpenAI and Gemini: a file of requests goes up, a file of replies comes back.
public sealed class OtherBatchTests : DocumentTest
{
    Action<TranslateOptions> For(string provider, bool batch = true) => o =>
    {
        o.Provider = provider;
        o.BaseUrl = provider == "openai" ? _models.Url + "/v1" : _models.Url;
        o.Batch = batch;
    };

    [Theory]
    [InlineData("openai")]
    [InlineData("gemini")]
    public async Task Batch_gives_the_same_text_at_half_the_price(string provider)
    {
        var result = await Translate(Samples.Pdf(_folder), For(provider));
        Assert.Contains("Consignes de sécurité", Pages(Out)[0]);
        Assert.Contains("Plan d'entretien", Pages(Out)[1]);
        var batched = _models.Requests.Where(r => r.Batched).ToList();
        Assert.Contains(batched, r => r.Kind == "text");
        Assert.Equal(1, _models.BatchesSent);
        Assert.Contains(result.Usage.Calls, c => c.Batch);
        Assert.All(result.Usage.Calls.Where(c => c.Batch), c => Assert.Equal((c with { Batch = false }).CostUsd / 2, c.CostUsd));
        Assert.All(result.Usage.Calls.Where(c => c.Batch), c => Assert.True(c.CostUsd > 0));
        Assert.False(File.Exists(Path.Combine(Out + ".cache", "batches.json")));
    }

    [Fact]
    public async Task A_request_in_a_batch_of_OpenAI_is_the_one_a_single_call_sends()
    {
        await Translate(Samples.Pdf(_folder), For("openai"));
        var body = _models.Requests.First(r => r.Batched && r.Kind == "text").Body;
        Assert.Equal("gpt-6.2-sol", body.GetProperty("model").GetString());
        Assert.False(body.GetProperty("store").GetBoolean());
        Assert.False(body.TryGetProperty("stream", out _));
        var format = body.GetProperty("text").GetProperty("format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        Assert.True(format.GetProperty("strict").GetBoolean());
        Assert.True(format.GetProperty("schema").GetProperty("properties").TryGetProperty("blocks", out _));
        Assert.Equal("medium", body.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.Equal("system", body.GetProperty("input")[0].GetProperty("role").GetString());
        Assert.Contains("data:image/png;base64,", body.GetRawText());
        // The files hold the pages and the translations: none stays at the provider.
        Assert.Equal(["file-1", "out-batch_1"], _models.FilesDeleted.Order());
    }

    [Fact]
    public async Task A_request_in_a_batch_of_Gemini_is_the_one_a_single_call_sends()
    {
        await Translate(Samples.Pdf(_folder), For("gemini"));
        var request = _models.Requests.First(r => r.Batched && r.Kind == "text");
        Assert.Equal("fake-key", request.Key);
        var config = request.Body.GetProperty("generationConfig");
        Assert.Equal("application/json", config.GetProperty("responseMimeType").GetString());
        Assert.True(config.GetProperty("responseJsonSchema").GetProperty("properties").TryGetProperty("blocks", out _));
        Assert.Equal(["keep", "blocks"], config.GetProperty("responseJsonSchema").GetProperty("propertyOrdering").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("MEDIUM", config.GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
        Assert.Contains("You translate documents", request.Body.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.Equal("image/png", request.Body.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("inlineData").GetProperty("mimeType").GetString());
        Assert.Equal(["batches/1"], _models.BatchesDeleted);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("gemini")]
    public async Task Waits_for_a_batch_that_is_still_working(string provider)
    {
        _models.BatchDelay = 2;
        await Translate(Samples.Pdf(_folder), For(provider));
        Assert.Contains("Consignes de sécurité", Pages(Out)[0]);
        Assert.Equal(1, _models.BatchesSent);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("gemini")]
    public async Task Asks_again_at_the_normal_price_for_what_a_batch_failed(string provider)
    {
        _models.BatchFails = id => id.StartsWith("page-001");
        var result = await Translate(Samples.Pdf(_folder), For(provider));
        Assert.Contains("Consignes de sécurité", Pages(Out)[0]);
        Assert.Contains("Plan d'entretien", Pages(Out)[1]);
        Assert.Contains(result.Usage.Calls, c => c.Name.StartsWith("page-001") && !c.Batch);
        Assert.Contains(result.Usage.Calls, c => c.Name.StartsWith("page-002") && c.Batch);
        Assert.Contains(_log, s => s.Contains("failed and are sent again"));
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("gemini")]
    public async Task Asks_again_for_a_reply_that_a_batch_cut_off(string provider)
    {
        _models.StopReason = "blocked";
        _models.Reply = r => { if (!r.Batched) _models.StopReason = "end_turn"; return null; };
        var result = await Translate(Samples.Pdf(_folder), For(provider));
        Assert.Contains("Consignes de sécurité", Pages(Out)[0]);
        Assert.Contains(result.Usage.Calls, c => c.Name.StartsWith("page-001") && !c.Batch);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("gemini")]
    public async Task Picks_up_a_batch_after_an_interruption_and_goes_on_when_it_is_gone(string provider)
    {
        string input = Samples.Pdf(_folder);
        _models.BatchDelay = int.MaxValue;
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Translate(input, o =>
        {
            For(provider)(o);
            var log = o.Log!;
            o.Log = s => { log(s); if (s.Contains("as a batch")) stop.Cancel(); };
        }, stop.Token));
        Assert.Equal(1, _models.BatchesSent);

        _models.BatchDelay = 1;
        await Translate(input, For(provider));
        Assert.Equal(1, _models.BatchesSent);
        Assert.Contains("Consignes de sécurité", Pages(Out)[0]);

        // The provider no longer knows the batch: a new one is sent.
        File.Delete(Out);
        Directory.Delete(Out + ".cache", true);
        _models.BatchDelay = int.MaxValue;
        using var again = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Translate(input, o =>
        {
            For(provider)(o);
            var log = o.Log!;
            o.Log = s => { log(s); if (s.Contains("as a batch")) again.Cancel(); };
        }, again.Token));
        _models.ForgetBatches();
        _models.BatchDelay = 0;
        await Translate(input, For(provider));
        Assert.Equal(3, _models.BatchesSent);
        Assert.Contains("Consignes de sécurité", Pages(Out)[0]);
    }
}
