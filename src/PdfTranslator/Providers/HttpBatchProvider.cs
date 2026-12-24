using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PdfTranslator;

/// <summary>
/// Batches of a provider whose library has no typed calls for them: the requests go to its web API as the documentation describes them.
/// A single request is still answered by the provider's own library.
/// </summary>
abstract class HttpBatchProvider(IModelProvider single, HttpClient http) : IBatchProvider, IDisposable
{
    const int Attempts = 6; // 429 and 5xx

    public string Model => single.Model;
    public ImageLimits Images => single.Images;
    public BoxFormat Boxes => single.Boxes;
    public abstract long MaxBatchBytes { get; }

    public Task<ModelReply> AskAsync(ModelRequest request, Action started, CancellationToken ct) => single.AskAsync(request, started, ct);
    public abstract Task<string> CreateBatchAsync(IReadOnlyList<ModelRequest> requests, CancellationToken ct);
    public abstract Task<BatchState?> GetBatchAsync(string id, CancellationToken ct);
    public abstract IAsyncEnumerable<(string RequestId, ModelReply? Reply)> ReadBatchAsync(string id, CancellationToken ct);
    public abstract Task DeleteBatchAsync(string id);

    public void Dispose()
    {
        (single as IDisposable)?.Dispose();
        http.Dispose();
    }

    /// <param name="make">a new message for every attempt: one that was sent cannot be sent again</param>
    /// <param name="missing">what to do when the provider does not know the address</param>
    /// <returns>null when it is missing and that is allowed</returns>
    protected async Task<HttpResponseMessage?> SendAsync(string what, Func<HttpRequestMessage> make, CancellationToken ct, bool missingAllowed = false)
    {
        for (int attempt = 1; ; attempt++)
        {
            HttpResponseMessage response;
            try { response = await http.SendAsync(make(), HttpCompletionOption.ResponseHeadersRead, ct); }
            catch (HttpRequestException e) when (attempt < Attempts) { await Task.Delay(Pause(attempt, null), ct); _ = e; continue; }
            catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException && !ct.IsCancellationRequested) { throw new TranslationException($"{what}: {e.Message}", e); }
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                if (missingAllowed && response.StatusCode == HttpStatusCode.NotFound) return null;
                bool again = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
                if (again && attempt < Attempts) { await Task.Delay(Pause(attempt, response.Headers.RetryAfter?.Delta), ct); continue; }
                string body = await response.Content.ReadAsStringAsync(ct);
                throw new TranslationException($"{what}: {(int)response.StatusCode} {Message(body)}");
            }
        }

        static TimeSpan Pause(int attempt, TimeSpan? asked) => asked is { } t && t < TimeSpan.FromMinutes(2) ? t : TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, attempt - 1)));

        // Both providers answer an error with { "error": { "message": ... } }.
        static string Message(string body)
        {
            try
            {
                using var json = JsonDocument.Parse(body);
                if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var error)
                    && error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message)) return message.GetString() ?? body;
            }
            catch (JsonException) { }
            return body.Length > 300 ? body[..300] : body;
        }
    }

    protected async Task<JsonElement?> JsonAsync(string what, Func<HttpRequestMessage> make, CancellationToken ct, bool missingAllowed = false)
    {
        using var response = await SendAsync(what, make, ct, missingAllowed);
        if (response is null) return null;
        string text = await response.Content.ReadAsStringAsync(ct);
        try { return JsonDocument.Parse(text.Length == 0 ? "{}" : text).RootElement.Clone(); }
        catch (JsonException e) { throw new TranslationException($"{what}: the reply is not JSON. {e.Message}", e); }
    }

    /// The lines of a result file. A line that is not JSON is left out: its request then counts as not answered and is asked again.
    protected async IAsyncEnumerable<JsonElement> LinesAsync(string what, Func<HttpRequestMessage> make, [EnumeratorCancellation] CancellationToken ct)
    {
        using var response = (await SendAsync(what, make, ct))!;
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct), Encoding.UTF8);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonElement row;
            try { row = JsonDocument.Parse(line).RootElement.Clone(); } catch (JsonException) { continue; }
            if (row.ValueKind == JsonValueKind.Object) yield return row;
        }
    }

    /// One request per line.
    protected static byte[] JsonLines(IEnumerable<JsonObject> rows)
    {
        using var all = new MemoryStream();
        foreach (var row in rows)
        {
            using (var writer = new Utf8JsonWriter(all)) row.WriteTo(writer);
            all.WriteByte((byte)'\n');
        }
        return all.ToArray();
    }

    protected static JsonElement? At(JsonElement? from, params string[] path)
    {
        foreach (string name in path)
            from = from is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var next) && next.ValueKind != JsonValueKind.Null ? next : null;
        return from;
    }

    protected static string? Text(JsonElement? from, params string[] path) => At(from, path) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;

    protected static long Count(JsonElement? from, params string[] path) =>
        At(from, path) is { } n ? n.ValueKind == JsonValueKind.Number && n.TryGetInt64(out long value) ? value : long.TryParse(n.ToString(), out value) ? value : 0 : 0;
}

/// <summary>OpenAI's Batch API for the Responses API: a file of requests goes up, a file of replies comes back within a day, at half the price.</summary>
sealed class OpenAIBatchProvider(IModelProvider single, HttpClient http, string address, string key) : HttpBatchProvider(single, http)
{
    static readonly string[] Finished = ["completed", "failed", "expired", "cancelled"];

    public override long MaxBatchBytes => 190_000_000; // a file of requests may have 200 MB

    HttpRequestMessage Message(HttpMethod method, string path, HttpContent? content = null)
    {
        var message = new HttpRequestMessage(method, $"{address}/{path}") { Content = content };
        message.Headers.Authorization = new("Bearer", key);
        return message;
    }

    static StringContent Json(JsonObject body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    /// The same request that the library sends for a single call, without the stream.
    JsonObject Body(ModelRequest r)
    {
        var content = new JsonArray();
        if (r.Png != null) content.Add(new JsonObject { ["type"] = "input_image", ["image_url"] = "data:image/png;base64," + Convert.ToBase64String(r.Png) });
        content.Add(new JsonObject { ["type"] = "input_text", ["text"] = r.Prompt });
        return new JsonObject
        {
            ["model"] = Model,
            ["reasoning"] = new JsonObject { ["effort"] = "medium" },
            ["text"] = new JsonObject { ["format"] = new JsonObject { ["type"] = "json_schema", ["name"] = "reply", ["schema"] = JsonNode.Parse(r.Schema), ["strict"] = true } },
            ["input"] = new JsonArray(
                new JsonObject { ["type"] = "message", ["role"] = "system", ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = r.System }) },
                new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = content }),
            ["store"] = false, // OpenAI keeps replies for later use otherwise
        };
    }

    public override async Task<string> CreateBatchAsync(IReadOnlyList<ModelRequest> requests, CancellationToken ct)
    {
        byte[] lines = JsonLines(requests.Select(r => new JsonObject { ["custom_id"] = r.Id, ["method"] = "POST", ["url"] = "/v1/responses", ["body"] = Body(r) }));
        var file = await JsonAsync("Could not send the batch", () =>
        {
            var part = new ByteArrayContent(lines);
            part.Headers.ContentType = new("application/jsonl");
            return Message(HttpMethod.Post, "files", new MultipartFormDataContent { { new StringContent("batch"), "purpose" }, { part, "file", "batch.jsonl" } });
        }, ct);
        string fileId = Text(file, "id") ?? throw new TranslationException("Could not send the batch: the upload gave no file id.");
        var batch = await JsonAsync("Could not send the batch", () => Message(HttpMethod.Post, "batches",
            Json(new JsonObject { ["input_file_id"] = fileId, ["endpoint"] = "/v1/responses", ["completion_window"] = "24h" })), ct);
        return Text(batch, "id") ?? throw new TranslationException("Could not send the batch: the reply has no batch id.");
    }

    Task<JsonElement?> Batch(string id, CancellationToken ct) => JsonAsync($"Batch {id}", () => Message(HttpMethod.Get, $"batches/{Uri.EscapeDataString(id)}"), ct, missingAllowed: true);

    public override async Task<BatchState?> GetBatchAsync(string id, CancellationToken ct)
    {
        if (await Batch(id, ct) is not { } batch) return null;
        return new(Finished.Contains(Text(batch, "status")), DateTimeOffset.FromUnixTimeSeconds(Count(batch, "created_at")));
    }

    // What ran out of time or failed is in a second file. A batch that was refused as a whole has no file: all its requests are asked again.
    public override async IAsyncEnumerable<(string RequestId, ModelReply? Reply)> ReadBatchAsync(string id, [EnumeratorCancellation] CancellationToken ct)
    {
        var batch = await Batch(id, ct);
        foreach (string name in new[] { "output_file_id", "error_file_id" })
        {
            if (Text(batch, name) is not { } file) continue;
            await foreach (var row in LinesAsync($"Batch {id}", () => Message(HttpMethod.Get, $"files/{Uri.EscapeDataString(file)}/content"), ct))
            {
                if (Text(row, "custom_id") is not { } request) continue;
                yield return (request, Count(row, "response", "status_code") == 200 && At(row, "response", "body") is { } body ? Read(body) : null);
            }
        }
    }

    ModelReply Read(JsonElement body)
    {
        var text = new StringBuilder();
        string? refusal = null;
        foreach (var item in At(body, "output") is { ValueKind: JsonValueKind.Array } items ? items.EnumerateArray() : default)
        {
            if (Text(item, "type") != "message" || At(item, "content") is not { ValueKind: JsonValueKind.Array } parts) continue;
            foreach (var part in parts.EnumerateArray())
                if (Text(part, "type") == "output_text") text.Append(Text(part, "text"));
                else if (Text(part, "type") == "refusal") refusal = "refusal";
        }
        string status = Text(body, "status") ?? "";
        bool complete = status == "completed" && refusal is null && text.Length > 0;
        string reason = refusal ?? Text(body, "incomplete_details", "reason") ?? Text(body, "error", "message") ?? (complete || text.Length > 0 ? status : "empty reply");
        long input = Count(body, "usage", "input_tokens"), cached = Count(body, "usage", "input_tokens_details", "cached_tokens");
        long output = Math.Max(Count(body, "usage", "output_tokens"), Count(body, "usage", "total_tokens") - input);
        return new(text.ToString(), complete ? ReplyEnd.Complete : ReplyEnd.Failed, reason,
            At(body, "usage") is null ? [] : [new(Model, Math.Max(0, input - cached), 0, cached, output)]);
    }

    // A batch itself cannot be deleted. Its files hold the pages and the translations, and they would stay for 30 days.
    public override async Task DeleteBatchAsync(string id)
    {
        var batch = await Batch(id, CancellationToken.None);
        foreach (string name in new[] { "input_file_id", "output_file_id", "error_file_id" })
            if (Text(batch, name) is { } file)
                (await SendAsync($"Batch {id}", () => Message(HttpMethod.Delete, $"files/{Uri.EscapeDataString(file)}"), CancellationToken.None, missingAllowed: true))?.Dispose();
    }
}

/// <summary>The batch mode of the Gemini API: a file of requests goes up, a file of replies comes back within a day, at half the price.</summary>
sealed class GeminiBatchProvider(IModelProvider single, HttpClient http, string address, string key) : HttpBatchProvider(single, http)
{
    static readonly string[] Finished = ["SUCCEEDED", "FAILED", "CANCELLED", "EXPIRED"];

    public override long MaxBatchBytes => 200_000_000; // a file of requests may have 2 GB, and it is built in memory

    HttpRequestMessage Message(HttpMethod method, string path, HttpContent? content = null)
    {
        var message = new HttpRequestMessage(method, path.StartsWith("http") ? path : $"{address}/{path}") { Content = content };
        message.Headers.Add("x-goog-api-key", key);
        return message;
    }

    /// Gemini writes the properties of its reply in this order. Its library adds the same to the schema of a single call.
    static JsonNode Ordered(JsonNode schema)
    {
        if (schema is JsonObject o)
        {
            if (o["properties"] is JsonObject properties && !o.ContainsKey("propertyOrdering"))
                o["propertyOrdering"] = new JsonArray(properties.Select(p => (JsonNode)p.Key).ToArray());
            foreach (var child in o.Select(p => p.Value).OfType<JsonNode>().ToList()) Ordered(child);
        }
        else if (schema is JsonArray a)
            foreach (var child in a.OfType<JsonNode>().ToList()) Ordered(child);
        return schema;
    }

    /// The same request that the library sends for a single call.
    static JsonObject Body(ModelRequest r)
    {
        var parts = new JsonArray();
        if (r.Png != null) parts.Add(new JsonObject { ["inlineData"] = new JsonObject { ["data"] = Convert.ToBase64String(r.Png), ["mimeType"] = "image/png" } });
        parts.Add(new JsonObject { ["text"] = r.Prompt });
        return new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject { ["parts"] = parts, ["role"] = "user" }),
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = r.System }) },
            ["generationConfig"] = new JsonObject
            {
                ["responseMimeType"] = "application/json",
                ["responseJsonSchema"] = Ordered(JsonNode.Parse(r.Schema)!),
                ["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = "MEDIUM" },
            },
        };
    }

    // Replies of requests that are sent inside the call come back without their names, so the requests always go up as a file.
    public override async Task<string> CreateBatchAsync(IReadOnlyList<ModelRequest> requests, CancellationToken ct)
    {
        const string What = "Could not send the batch";
        byte[] lines = JsonLines(requests.Select(r => new JsonObject { ["key"] = r.Id, ["request"] = Body(r) }));
        string? upload;
        using (var start = await SendAsync(What, () =>
        {
            var message = Message(HttpMethod.Post, "upload/v1beta/files", new StringContent("""{"file":{"display_name":"pdf-translator-batch"}}""", Encoding.UTF8, "application/json"));
            message.Headers.Add("X-Goog-Upload-Protocol", "resumable");
            message.Headers.Add("X-Goog-Upload-Command", "start");
            message.Headers.Add("X-Goog-Upload-Header-Content-Length", lines.Length.ToString());
            message.Headers.Add("X-Goog-Upload-Header-Content-Type", "application/jsonl");
            return message;
        }, ct))
            upload = start!.Headers.TryGetValues("x-goog-upload-url", out var values) ? values.FirstOrDefault() : null;
        if (upload is null) throw new TranslationException($"{What}: the upload gave no address for the file.");
        var file = await JsonAsync(What, () =>
        {
            var message = Message(HttpMethod.Post, upload, new ByteArrayContent(lines));
            message.Headers.Add("X-Goog-Upload-Offset", "0");
            message.Headers.Add("X-Goog-Upload-Command", "upload, finalize");
            return message;
        }, ct);
        string fileName = Text(file, "file", "name") ?? throw new TranslationException($"{What}: the upload gave no file name.");
        var batch = await JsonAsync(What, () => Message(HttpMethod.Post, $"v1beta/models/{Uri.EscapeDataString(Model)}:batchGenerateContent", new StringContent(
            new JsonObject { ["batch"] = new JsonObject { ["display_name"] = "pdf-translator", ["input_config"] = new JsonObject { ["file_name"] = fileName } } }.ToJsonString(),
            Encoding.UTF8, "application/json")), ct);
        return Text(batch, "name") ?? throw new TranslationException($"{What}: the reply has no batch name.");
    }

    /// <param name="id">batches/...</param>
    Task<JsonElement?> Batch(string id, CancellationToken ct) => JsonAsync($"Batch {id}", () => Message(HttpMethod.Get, $"v1beta/{id}"), ct, missingAllowed: true);

    // The documentation shows the state and the results at more than one place of the reply. All of them are read.
    static string? Either(JsonElement batch, params string[][] paths) => paths.Select(p => Text(batch, p)).FirstOrDefault(t => t is not null);

    public override async Task<BatchState?> GetBatchAsync(string id, CancellationToken ct)
    {
        if (await Batch(id, ct) is not { } batch) return null;
        string state = Either(batch, ["metadata", "state"], ["state"]) ?? "";
        bool ended = At(batch, "done") is { ValueKind: JsonValueKind.True } || Finished.Any(state.EndsWith);
        var created = DateTimeOffset.TryParse(Either(batch, ["metadata", "createTime"], ["createTime"]), out var time) ? time : DateTimeOffset.UtcNow;
        return new(ended, created);
    }

    // A batch that failed or ran out of time has no file: all its requests are asked again.
    public override async IAsyncEnumerable<(string RequestId, ModelReply? Reply)> ReadBatchAsync(string id, [EnumeratorCancellation] CancellationToken ct)
    {
        if (await Batch(id, ct) is not { } batch) yield break;
        string? file = Either(batch, ["response", "responsesFile"], ["metadata", "output", "responsesFile"], ["output", "responsesFile"], ["dest", "fileName"], ["dest", "file_name"]);
        if (file is null) yield break;
        await foreach (var row in LinesAsync($"Batch {id}", () => Message(HttpMethod.Get, $"download/v1beta/{file}:download?alt=media"), ct))
        {
            if ((Text(row, "key") ?? Text(row, "metadata", "key")) is not { } request) continue;
            yield return (request, At(row, "response") is { } response ? Read(response) : null);
        }
    }

    ModelReply Read(JsonElement response)
    {
        var text = new StringBuilder();
        var candidate = At(response, "candidates") is { ValueKind: JsonValueKind.Array } all && all.GetArrayLength() > 0 ? all[0] : (JsonElement?)null;
        foreach (var part in At(candidate, "content", "parts") is { ValueKind: JsonValueKind.Array } parts ? parts.EnumerateArray() : default)
            if (At(part, "thought") is not { ValueKind: JsonValueKind.True }) text.Append(Text(part, "text"));
        string finish = Text(candidate, "finishReason") ?? Text(response, "promptFeedback", "blockReason") ?? "";
        bool complete = finish == "STOP" && text.Length > 0;
        long input = Count(response, "usageMetadata", "promptTokenCount"), cached = Count(response, "usageMetadata", "cachedContentTokenCount");
        // The thinking tokens are billed as output.
        long output = Math.Max(Count(response, "usageMetadata", "candidatesTokenCount") + Count(response, "usageMetadata", "thoughtsTokenCount"),
            Count(response, "usageMetadata", "totalTokenCount") - input);
        return new(text.ToString(), complete ? ReplyEnd.Complete : ReplyEnd.Failed, text.Length == 0 && finish is "" or "STOP" ? "empty reply" : finish,
            At(response, "usageMetadata") is null ? [] : [new(Model, Math.Max(0, input - cached), 0, cached, output)]);
    }

    // The file of requests is removed by Google after two days.
    public override async Task DeleteBatchAsync(string id) =>
        (await SendAsync($"Batch {id}", () => Message(HttpMethod.Delete, $"v1beta/{id}"), CancellationToken.None, missingAllowed: true))?.Dispose();
}
