using System.Text.RegularExpressions;
using SkiaSharp;
using Xunit;

namespace PdfTranslator.Tests;

/// The same document through every provider. Each library talks to the local stand-in in the format of its own API.
public sealed class ProviderTests : DocumentTest
{
    TranslateOptions Options(string? provider, string? model = null) => new()
    {
        Provider = provider,
        Model = model ?? (provider == "compatible" ? "local-model" : null),
        ApiKey = "fake-key",
        BaseUrl = provider is "openai" or "compatible" ? _models.Url + "/v1" : _models.Url,
        BatchPollSeconds = 1,
    };

    [Theory]
    [InlineData("claude", "/v1/messages", null)]
    [InlineData("openai", "/v1/responses", "gpt-6.2-sol")]
    [InlineData("gemini", "/models/gemini-4-carbon:streamGenerateContent", "gemini-4-carbon")]
    [InlineData("compatible", "/v1/chat/completions", "local-model")]
    public async Task Translates_with_every_provider(string provider, string path, string? model)
    {
        var result = await new DocumentTranslator(Options(provider)).TranslateAsync(Samples.Pdf(_folder), "French", Out);
        string text = string.Join(' ', Words(Out).Select(w => w.Text));
        Assert.Contains("Consignes de sécurité", text);
        Assert.DoesNotContain("Safety", text);
        Assert.Equal(1000 * result.Usage.Calls.Count, result.Usage.InputTokens); // cached tokens are not counted twice
        Assert.Equal(100 * result.Usage.Calls.Count, result.Usage.OutputTokens); // thinking is part of it
        if (model is null) return;
        Assert.All(_models.Requests, r => Assert.EndsWith(path, r.Path));
        Assert.All(_models.Requests, r => Assert.EndsWith("fake-key", r.Key));
        Assert.All(result.Usage.Calls, c => Assert.Equal(model, c.Model));
    }

    [Fact]
    public async Task Asks_OpenAI_for_a_strict_schema_and_not_to_store_the_reply()
    {
        await new DocumentTranslator(Options("openai")).TranslateAsync(Samples.Pdf(_folder), "French", Out);
        var body = _models.Requests.First(r => r.Kind == "text").Body;
        Assert.False(body.GetProperty("store").GetBoolean());
        var format = body.GetProperty("text").GetProperty("format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        Assert.True(format.GetProperty("strict").GetBoolean());
        Assert.True(format.GetProperty("schema").GetProperty("properties").TryGetProperty("blocks", out _));
        Assert.Equal("medium", body.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.Contains("data:image/png;base64,", body.GetRawText());
    }

    [Fact]
    public async Task Sends_Gemini_the_schema_and_the_picture()
    {
        await new DocumentTranslator(Options("gemini")).TranslateAsync(Samples.Pdf(_folder), "French", Out);
        string body = _models.Requests.First(r => r.Kind == "text").Body.GetRawText();
        Assert.Contains("application/json", body);
        Assert.Contains("\"blocks\"", body);
        Assert.Contains("image/png", body);
    }

    /// Claude and OpenAI count pixels, Gemini counts thousandths with y first, and OpenAI gets a smaller picture.
    [Theory]
    [InlineData("claude", 2576)]
    [InlineData("openai", 2048)]
    [InlineData("gemini", 2576)]
    [InlineData("compatible", 2048)]
    public async Task Finds_text_in_a_picture_at_the_right_place(string provider, int largest)
    {
        string input = Samples.Picture(_folder, out SKRectI ink);
        int sent = 0;
        _models.Reply = r =>
        {
            if (r.Kind != "image") return null;
            var size = Regex.Match(r.Prompt, @"This (\d+)x(\d+) px");
            sent = int.Parse(size.Groups[1].Value);
            float x = provider == "gemini" ? 1 : sent / 1000f, y = provider == "gemini" ? 1000f / 600 : x;
            int left = (int)(ink.Left * x), top = (int)(ink.Top * y), right = (int)(ink.Right * x), bottom = (int)(ink.Bottom * y);
            int[] box = provider == "gemini" ? [top, left, bottom, right] : [left, top, right, bottom];
            return new { items = new[] { new { b = new[] { box }, s = "WARNING", t = "ATTENTION", a = "l", w = true } } };
        };
        var result = await new DocumentTranslator(Options(provider)).TranslateAsync(input, "French", Out);
        Assert.InRange(sent, largest / 2, largest);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("not found"));
        var word = Assert.Single(Words(Out), w => w.Text == "ATTENTION");
        const float scale = 842f / 1000;
        Assert.InRange(word.BoundingBox.Left, ink.Left * scale - 6, ink.Left * scale + 6);
        Assert.InRange(505.2 - word.Letters[0].StartBaseLine.Y, ink.Bottom * scale - 12, ink.Bottom * scale + 12);
    }

    [Theory]
    [InlineData("gpt-6-luna", "/v1/responses")]
    [InlineData("gemini-3.8-flash", "/models/gemini-3.8-flash:streamGenerateContent")]
    public async Task Knows_the_provider_from_the_model(string model, string path)
    {
        var options = Options(null, model);
        if (model.StartsWith("gpt")) options.BaseUrl += "/v1";
        await new DocumentTranslator(options).TranslateAsync(Samples.Pdf(_folder), "French", Out);
        Assert.All(_models.Requests, r => Assert.EndsWith(path, r.Path));
    }

    [Fact]
    public async Task Accepts_JSON_in_a_code_block_and_asks_again_for_anything_else()
    {
        int asked = 0;
        _models.Reply = r => r.Kind != "text" ? null : Interlocked.Increment(ref asked) == 1 ? "Sorry, here is the page."
            : $"Here it is:\n```json\n{System.Text.Json.JsonSerializer.Serialize(FakeModels.Translate(FakeModels.Lines(r.Prompt)))}\n```";
        var options = Options("compatible");
        options.Pages = [1];
        await new DocumentTranslator(options).TranslateAsync(Samples.Pdf(_folder), "French", Out);
        Assert.Equal(2, asked);
        Assert.Contains(Words(Out), w => w.Text == "Consignes");
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("gemini")]
    [InlineData("compatible")]
    public async Task Reports_a_blocked_reply_and_counts_it(string provider)
    {
        _models.StopReason = "blocked";
        var translator = new DocumentTranslator(Options(provider));
        var error = await Assert.ThrowsAsync<TranslationException>(() => translator.TranslateAsync(Samples.Pdf(_folder), "French", Out));
        Assert.Contains("content_filter", error.Message);
        Assert.True(translator.Usage.TotalTokens > 0);
    }

    [Fact]
    public async Task A_cheaper_model_of_the_same_provider_goes_first_with_the_same_key_and_address()
    {
        var options = Options("claude");
        options.CheapModel = "claude-haiku-5-5";
        options.Ocr = OcrMode.Always;
        var result = await new DocumentTranslator(options).TranslateAsync(Samples.Pdf(_folder), "French", Out);
        string Model(FakeModels.Request r) => r.Body.GetProperty("model").GetString()!;
        Assert.All(_models.Requests.Where(r => r.Prompt.Contains("text: true when the image has text")), r => Assert.Equal("claude-haiku-5-5", Model(r)));
        Assert.Contains(_models.Requests, r => r.Kind == "text" && Model(r) == "claude-haiku-5-5");
        Assert.All(_models.Requests.Where(r => r.Kind is "terms" or "titles"), r => Assert.Equal("claude-opus-5-6", Model(r)));
        Assert.Contains(result.Usage.Calls, c => c.Model == "claude-haiku-5-5");
        Assert.Contains("Consignes de sécurité", Pages(Out)[0]);
    }

    [Fact]
    public async Task A_cheaper_model_of_another_provider_needs_the_key_of_that_provider()
    {
        string? before = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        Environment.SetEnvironmentVariable("GEMINI_API_KEY", null);
        try
        {
            var options = Options("claude");
            options.CheapModel = "gemini-3.8-flash";
            var e = await Assert.ThrowsAsync<TranslationException>(() => new DocumentTranslator(options).TranslateAsync(Samples.Pdf(_folder), "French", Out));
            Assert.Contains("GEMINI_API_KEY", e.Message);
            Assert.Empty(_models.Requests);
        }
        finally { Environment.SetEnvironmentVariable("GEMINI_API_KEY", before); }
    }

    [Fact]
    public async Task Explains_wrong_settings_before_any_request()
    {
        async Task<string> Error(TranslateOptions options) =>
            (await Assert.ThrowsAsync<TranslationException>(() => new DocumentTranslator(options).TranslateAsync(Samples.Pdf(_folder), "French", Out))).Message;
        Assert.Contains("Unknown provider", await Error(Options("nobody")));
        Assert.Contains("--provider", await Error(Options(null, "some-model")));
        Assert.Contains("--base-url", await Error(new() { Provider = "compatible", Model = "x" }));
        Assert.Contains("--model", await Error(new() { Provider = "compatible", BaseUrl = _models.Url }));
        var batch = Options("compatible", "some-model");
        batch.Batch = true;
        Assert.Contains("--batch", await Error(batch));
        Assert.Empty(_models.Requests);
    }

    sealed class WordList : IModelProvider
    {
        public string Model => "word-list";
        public ImageLimits Images { get; } = new(1, 1000, 1_000_000);
        public BoxFormat Boxes => BoxFormat.Pixels;

        public Task<ModelReply> AskAsync(ModelRequest request, Action started, CancellationToken ct) => Task.FromResult(new ModelReply(
            request.Name.Contains("-text") ? System.Text.Json.JsonSerializer.Serialize(FakeModels.Translate(FakeModels.Lines(request.Prompt)))
                : request.Name == "terms" ? """{"terms":[],"labels":[]}""" : """{"titles":[]}""", ReplyEnd.Complete, "done", []));
    }

    /// What somebody does who adds a provider without changing this project.
    [Fact]
    public async Task Takes_a_provider_from_outside()
    {
        await new DocumentTranslator(new() { CustomProvider = new WordList() }).TranslateAsync(Samples.Pdf(_folder), "French", Out);
        Assert.Contains(Words(Out), w => w.Text == "Consignes");
        File.Delete(Out);
        Directory.Delete(Out + ".cache", true);

        ModelProviders.Register(new(["words"], "word-list", "WORDS_API_KEY", ["word-"], _ => new WordList()) { KeyRequired = false });
        await new DocumentTranslator(new() { Provider = "words" }).TranslateAsync(Samples.Pdf(_folder), "French", Out);
        Assert.Contains(Words(Out), w => w.Text == "Consignes");
        Assert.Empty(_models.Requests);
    }
}
