using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PdfTranslator.Tests;

/// A local stand-in for the APIs of all providers: answers from a word list, so the tests cost nothing and send nothing.
sealed partial class FakeModels : IDisposable
{
    public sealed record Request(string Kind, string Prompt, JsonElement Body, bool Batched, string Path = "", string? Key = null);
    public sealed record Line(int Id, string Text);

    readonly HttpListener _http = new();
    readonly ConcurrentDictionary<string, JsonElement> _batches = new();
    public string Url { get; }
    public ConcurrentQueue<Request> Requests { get; } = new();

    /// Set by a test to answer differently. Null means the default reply.
    public Func<Request, object?> Reply { get; set; } = _ => null;
    public string StopReason { get; set; } = "end_turn";
    /// What it can translate. All other lines are kept.
    public IReadOnlyDictionary<string, string> Dictionary { get; set; } = Samples.French;

    /// The tokens of a streamed reply of Claude.
    public object Usage { get; set; } = new { output_tokens = 100 };

    /// How many times a batch is asked for before it is done.
    public int BatchDelay { get; set; }
    /// Requests of a batch that fail, by their id.
    public Func<string, bool> BatchFails { get; set; } = _ => false;
    public int BatchesSent { get; private set; }
    public ConcurrentQueue<string> BatchesDeleted { get; } = new();
    public void ForgetBatches() { _batches.Clear(); _jobs.Clear(); }

    /// Files of requests that were uploaded for a batch of OpenAI or Gemini, and the batches made from them, by their id.
    readonly ConcurrentDictionary<string, string> _files = new(), _jobs = new();
    public ConcurrentQueue<string> FilesDeleted { get; } = new();
    int _uploads;

    public FakeModels()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
        probe.Stop();
        _http.Prefixes.Add(Url + "/");
        _http.Start();
        _ = Task.Run(async () =>
        {
            while (_http.IsListening)
            {
                HttpListenerContext context;
                try { context = await _http.GetContextAsync(); } catch { return; }
                _ = Task.Run(() => Handle(context));
            }
        });
    }

    public void Dispose() => _http.Close();

    [GeneratedRegex(@"^(\d+) \[[-\d,]+\](?: turned \S+)? s\d+ (.*)$", RegexOptions.Multiline)] private static partial Regex Row();
    [GeneratedRegex(@"</?[sf]\d+/?>")] private static partial Regex Tag();

    public static List<Line> Lines(string prompt) =>
        Row().Matches(prompt).Select(m => new Line(int.Parse(m.Groups[1].Value), Tag().Replace(m.Groups[2].Value, "").Trim())).ToList();

    public static object Translate(IEnumerable<Line> lines, Func<string, string>? change = null, IReadOnlyDictionary<string, string>? words = null)
    {
        words ??= Samples.French;
        var known = lines.ToLookup(l => words.ContainsKey(l.Text));
        return new
        {
            keep = known[false].Select(l => l.Id),
            blocks = known[true].Select(l => new { l = new[] { l.Id }, a = "l", t = (change ?? (t => t))(words[l.Text]) }),
        };
    }

    /// The user's prompt is the last text that holds one, wherever the API puts it.
    static string PromptOf(JsonElement body)
    {
        var texts = new List<string>();
        void Walk(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Array) foreach (var x in e.EnumerateArray()) Walk(x);
            else if (e.ValueKind == JsonValueKind.Object)
                foreach (var x in e.EnumerateObject())
                    if (x is { Name: "text" or "content", Value.ValueKind: JsonValueKind.String }) texts.Add(x.Value.GetString()!);
                    else Walk(x.Value);
        }
        foreach (string name in new[] { "messages", "input", "contents" })
            if (body.TryGetProperty(name, out var part)) Walk(part);
        return texts.Last();
    }

    string Answer(JsonElement body, bool batched, string path = "", string? key = null)
    {
        string prompt = PromptOf(body);
        string kind = prompt.Contains("title and the bookmarks") ? "titles" : prompt.Contains("distinct text lines") ? "terms"
            : prompt.Contains("Text lines, one per row") ? "text" : "image";
        var request = new Request(kind, prompt, body, batched, path, key);
        Requests.Enqueue(request);
        var reply = Reply(request);
        return reply as string ?? JsonSerializer.Serialize(reply ?? kind switch
        {
            "titles" => new { titles = Array.Empty<object>() },
            "terms" => new { terms = Array.Empty<object>(), labels = Array.Empty<object>() },
            "text" => Translate(Lines(prompt), words: Dictionary),
            _ => new { items = Array.Empty<object>() },
        });
    }

    object Message(JsonElement body, string text) => new
    {
        id = "msg_1",
        type = "message",
        role = "assistant",
        model = body.GetProperty("model").GetString(),
        content = new[] { new { type = "text", text, citations = (object?)null } },
        stop_reason = StopReason,
        stop_sequence = (string?)null,
        usage = new { input_tokens = 1000, output_tokens = 100 },
    };

    void Handle(HttpListenerContext context)
    {
        try
        {
            string path = context.Request.Url!.AbsolutePath, method = context.Request.HttpMethod;
            if (OtherBatches(context, path, method)) return;
            if (method == "POST")
            {
                var body = JsonDocument.Parse(new StreamReader(context.Request.InputStream, Encoding.UTF8).ReadToEnd()).RootElement;
                string? key = context.Request.Headers["x-goog-api-key"] ?? context.Request.Headers["Authorization"];
                if (path.EndsWith("/responses")) { OpenAI(context, body, Answer(body, false, path, key)); return; }
                if (path.EndsWith("/chat/completions")) { Chat(context, body, Answer(body, false, path, key)); return; }
                if (path.EndsWith(":streamGenerateContent")) { Gemini(context, Answer(body, false, path, key)); return; }
                if (!path.EndsWith("/batches")) { Stream(context, body); return; }
                string id = $"msgbatch_{++BatchesSent}";
                _batches[id] = body.GetProperty("requests");
                Json(context, Batch(id));
                return;
            }
            string batch = path.Split('/')[4];
            if (!_batches.TryGetValue(batch, out var requests))
                Json(context, new { type = "error", error = new { type = "not_found_error", message = "none" } }, 404);
            else if (method == "DELETE") { BatchesDeleted.Enqueue(batch); Json(context, new { id = batch, type = "message_batch_deleted" }); }
            else if (!path.EndsWith("/results")) Json(context, Batch(batch, BatchDelay-- > 0));
            else
                Send(context, "application/x-jsonl", string.Concat(requests.EnumerateArray().Select(r => JsonSerializer.Serialize(new
                {
                    custom_id = r.GetProperty("custom_id").GetString(),
                    result = BatchFails(r.GetProperty("custom_id").GetString()!)
                        ? (object)new { type = "errored", error = new { type = "error", error = new { type = "api_error", message = "failed" } } }
                        : new { type = "succeeded", message = Message(r.GetProperty("params"), Answer(r.GetProperty("params"), true)) },
                }) + "\n")));
        }
        catch (Exception e) { try { Json(context, new { type = "error", error = new { type = "invalid_request_error", message = e.ToString() } }, 400); } catch { } }
    }

    /// The batches of OpenAI and of Gemini: a file of requests goes up, a file of replies is fetched.
    bool OtherBatches(HttpListenerContext context, string path, string method)
    {
        string Body() => new StreamReader(context.Request.InputStream, Encoding.UTF8).ReadToEnd();
        var rows = (string job) => _files[_jobs[job]].Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        bool ok = StopReason == "end_turn";

        // OpenAI
        if (path == "/v1/files" && method == "POST")
        {
            string all = Body(), boundary = "--" + context.Request.ContentType!.Split("boundary=")[1].Trim('"');
            if (!all.Contains("name=purpose") && !all.Contains("name=\"purpose\"") || !all.Contains("\r\n\r\nbatch\r\n")) throw new InvalidOperationException("purpose is not batch");
            string part = all.Split(boundary).Single(x => x.Contains("filename="));
            string id = $"file-{Interlocked.Increment(ref _uploads)}";
            _files[id] = part[(part.IndexOf("\r\n\r\n") + 4)..].TrimEnd('\r', '\n');
            Json(context, new { id, @object = "file", purpose = "batch" });
        }
        else if (path == "/v1/batches" && method == "POST")
        {
            var body = JsonDocument.Parse(Body()).RootElement;
            if (body.GetProperty("endpoint").GetString() != "/v1/responses" || body.GetProperty("completion_window").GetString() != "24h") throw new InvalidOperationException("wrong batch");
            string id = $"batch_{++BatchesSent}";
            _jobs[id] = body.GetProperty("input_file_id").GetString()!;
            Json(context, new { id, @object = "batch", status = "validating", created_at = 1767225600 });
        }
        else if (path.StartsWith("/v1/batches/") && method == "GET")
        {
            string id = path.Split('/')[3];
            if (!_jobs.TryGetValue(id, out string? input)) { Json(context, new { error = new { message = "No batch found", type = "invalid_request_error" } }, 404); return true; }
            bool working = BatchDelay-- > 0, failures = rows(id).Any(r => BatchFails(r.GetProperty("custom_id").GetString()!));
            Json(context, new
            {
                id,
                @object = "batch",
                status = working ? "in_progress" : "completed",
                input_file_id = input,
                output_file_id = working ? null : $"out-{id}",
                error_file_id = working || !failures ? null : $"err-{id}",
                created_at = 1767225600,
            });
        }
        else if (path.StartsWith("/v1/files/") && path.EndsWith("/content") && method == "GET")
        {
            string file = path.Split('/')[3], job = file[4..];
            bool errors = file.StartsWith("err-");
            Send(context, "application/jsonl", string.Concat(rows(job).Where(r => BatchFails(r.GetProperty("custom_id").GetString()!) == errors).Select(r =>
            {
                var body = r.GetProperty("body");
                string custom_id = r.GetProperty("custom_id").GetString()!;
                if (errors) return JsonSerializer.Serialize(new { id = "batch_req_1", custom_id, response = (object?)null, error = new { code = "batch_expired", message = "expired" } }) + "\n";
                string text = Answer(body, true, "/v1/batches");
                return JsonSerializer.Serialize(new
                {
                    id = "batch_req_1",
                    custom_id,
                    response = new
                    {
                        status_code = 200,
                        request_id = "req_1",
                        body = new
                        {
                            id = "resp_1",
                            @object = "response",
                            status = ok ? "completed" : "incomplete",
                            incomplete_details = ok ? null : new { reason = "content_filter" },
                            model = body.GetProperty("model").GetString(),
                            output = new[] { new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text } } } },
                            usage = new { input_tokens = 1000, input_tokens_details = new { cached_tokens = 400 }, output_tokens = 100, output_tokens_details = new { reasoning_tokens = 30 }, total_tokens = 1100 },
                        },
                    },
                    error = (object?)null,
                }) + "\n";
            })));
        }
        else if (path.StartsWith("/v1/files/") && method == "DELETE")
        {
            FilesDeleted.Enqueue(path.Split('/')[3]);
            Json(context, new { id = path.Split('/')[3], @object = "file", deleted = true });
        }

        // Gemini
        else if (path == "/upload/v1beta/files" && method == "POST" && context.Request.Headers["X-Goog-Upload-Command"] == "start")
        {
            if (context.Request.Headers["X-Goog-Upload-Protocol"] != "resumable") throw new InvalidOperationException("not resumable");
            context.Response.Headers["x-goog-upload-url"] = $"{Url}/upload/v1beta/files?upload_id={Interlocked.Increment(ref _uploads)}";
            Json(context, new { });
        }
        else if (path == "/upload/v1beta/files" && method == "POST")
        {
            if (context.Request.Headers["X-Goog-Upload-Command"] != "upload, finalize") throw new InvalidOperationException("not finalized");
            string name = $"files/{context.Request.QueryString["upload_id"]}";
            _files[name] = Body();
            Json(context, new { file = new { name, uri = $"{Url}/v1beta/{name}" } });
        }
        else if (path.EndsWith(":batchGenerateContent") && method == "POST")
        {
            var body = JsonDocument.Parse(Body()).RootElement;
            string name = $"batches/{++BatchesSent}";
            _jobs[name] = body.GetProperty("batch").GetProperty("input_config").GetProperty("file_name").GetString()!;
            Json(context, new { name, metadata = new { state = "JOB_STATE_PENDING" } });
        }
        else if (path.StartsWith("/v1beta/batches/") && method == "GET")
        {
            string name = path["/v1beta/".Length..];
            if (!_jobs.ContainsKey(name)) { Json(context, new { error = new { code = 404, message = "Batch not found", status = "NOT_FOUND" } }, 404); return true; }
            bool working = BatchDelay-- > 0;
            Json(context, new
            {
                name,
                metadata = new { state = working ? "JOB_STATE_RUNNING" : "JOB_STATE_SUCCEEDED", createTime = "2026-01-01T00:00:00Z" },
                done = !working,
                response = working ? null : new { responsesFile = $"files/out-{name.Split('/')[1]}" },
            });
        }
        else if (path.StartsWith("/download/v1beta/files/out-") && method == "GET")
        {
            string job = "batches/" + path.Split("out-")[1].Split(':')[0];
            Send(context, "application/jsonl", string.Concat(rows(job).Select(r =>
            {
                string key = r.GetProperty("key").GetString()!;
                if (BatchFails(key)) return JsonSerializer.Serialize(new { key, error = new { code = 13, message = "failed" } }) + "\n";
                string text = Answer(r.GetProperty("request"), true, "/v1beta/batches", context.Request.Headers["x-goog-api-key"]);
                return JsonSerializer.Serialize(new
                {
                    key,
                    response = new
                    {
                        candidates = new[] { new { index = 0, content = new { role = "model", parts = new object[] { new { text = "thinking", thought = true }, new { text } } }, finishReason = ok ? "STOP" : "SAFETY" } },
                        usageMetadata = new { promptTokenCount = 1000, cachedContentTokenCount = 400, candidatesTokenCount = 70, thoughtsTokenCount = 30, totalTokenCount = 1100 },
                    },
                }) + "\n";
            })));
        }
        else if (path.StartsWith("/v1beta/batches/") && method == "DELETE")
        {
            BatchesDeleted.Enqueue(path["/v1beta/".Length..]);
            Json(context, new { });
        }
        else return false;
        return true;
    }

    object Batch(string id, bool working = false) => new
    {
        id,
        type = "message_batch",
        processing_status = working ? "in_progress" : "ended",
        request_counts = new { processing = 0, succeeded = _batches[id].GetArrayLength(), errored = 0, canceled = 0, expired = 0 },
        created_at = "2026-01-01T00:00:00Z",
        expires_at = "2026-01-02T00:00:00Z",
        ended_at = working ? null : "2026-01-01T01:00:00Z",
        archived_at = (string?)null,
        cancel_initiated_at = (string?)null,
        results_url = working ? null : $"{Url}/v1/messages/batches/{id}/results",
    };

    void Stream(HttpListenerContext context, JsonElement body)
    {
        string text = Answer(body, false);
        var sse = new StringBuilder();
        void Event(string type, object data) => sse.Append($"event: {type}\ndata: {JsonSerializer.Serialize(data)}\n\n");
        Event("message_start", new { type = "message_start", message = new { id = "msg_1", type = "message", role = "assistant", model = body.GetProperty("model").GetString(), content = Array.Empty<object>(), stop_reason = (string?)null, stop_sequence = (string?)null, usage = new { input_tokens = 1000, output_tokens = 1 } } });
        Event("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } });
        Event("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text } });
        Event("content_block_stop", new { type = "content_block_stop", index = 0 });
        Event("message_delta", new { type = "message_delta", delta = new { stop_reason = StopReason, stop_sequence = (string?)null }, usage = Usage });
        Event("message_stop", new { type = "message_stop" });
        Send(context, "text/event-stream", sse.ToString());
    }

    static string Data(object data) => $"data: {JsonSerializer.Serialize(data)}\n\n";

    /// OpenAI's Responses API.
    void OpenAI(HttpListenerContext context, JsonElement body, string text)
    {
        string? model = body.GetProperty("model").GetString();
        object Response(string status, object[] output, object? usage) => new
        {
            id = "resp_1",
            @object = "response",
            created_at = 1,
            status,
            model,
            output,
            usage,
            error = (object?)null,
            instructions = (string?)null,
            metadata = new { },
            incomplete_details = status == "incomplete" ? new { reason = "content_filter" } : null,
            parallel_tool_calls = true,
            tools = Array.Empty<object>(),
            tool_choice = "auto",
            temperature = 1,
            top_p = 1,
        };
        object Item(string status, object[] content) => new { id = "msg_1", type = "message", role = "assistant", status, content };
        object[] full = [new { type = "output_text", text, annotations = Array.Empty<object>() }];
        bool ok = StopReason == "end_turn";
        var usage = new { input_tokens = 1000, input_tokens_details = new { cached_tokens = 400 }, output_tokens = 100, output_tokens_details = new { reasoning_tokens = 30 }, total_tokens = 1100 };
        string last = ok ? "response.completed" : "response.incomplete";
        Send(context, "text/event-stream",
            Data(new { type = "response.created", sequence_number = 0, response = Response("in_progress", [], null) }) +
            Data(new { type = "response.output_item.added", sequence_number = 1, output_index = 0, item = Item("in_progress", []) }) +
            Data(new { type = "response.output_text.delta", sequence_number = 2, item_id = "msg_1", output_index = 0, content_index = 0, delta = text, logprobs = Array.Empty<object>() }) +
            Data(new { type = "response.output_item.done", sequence_number = 3, output_index = 0, item = Item("completed", full) }) +
            Data(new { type = last, sequence_number = 4, response = Response(ok ? "completed" : "incomplete", [Item("completed", full)], usage) }));
    }

    /// The Chat Completions format that many services share.
    void Chat(HttpListenerContext context, JsonElement body, string text)
    {
        string? model = body.GetProperty("model").GetString();
        object Chunk(object[] choices, object? usage = null) => new { id = "chat_1", @object = "chat.completion.chunk", created = 1, model, choices, usage };
        Send(context, "text/event-stream",
            Data(Chunk([new { index = 0, delta = new { role = "assistant", content = text }, finish_reason = (string?)null }])) +
            Data(Chunk([new { index = 0, delta = new { }, finish_reason = StopReason == "end_turn" ? "stop" : "content_filter" }])) +
            Data(Chunk([], new { prompt_tokens = 1000, completion_tokens = 100, total_tokens = 1100 })) + "data: [DONE]\n\n");
    }

    void Gemini(HttpListenerContext context, string text) => Send(context, "text/event-stream", Data(new
    {
        candidates = new[] { new { index = 0, content = new { role = "model", parts = new[] { new { text } } }, finishReason = StopReason == "end_turn" ? "STOP" : "SAFETY" } },
        usageMetadata = new { promptTokenCount = 1000, cachedContentTokenCount = 400, candidatesTokenCount = 70, thoughtsTokenCount = 30, totalTokenCount = 1100 },
        modelVersion = "gemini-test",
    }));

    static void Json(HttpListenerContext context, object data, int status = 200) => Send(context, "application/json", JsonSerializer.Serialize(data), status);

    static void Send(HttpListenerContext context, string type, string text, int status = 200)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        context.Response.StatusCode = status;
        context.Response.ContentType = type;
        context.Response.ContentLength64 = bytes.Length;
        context.Response.OutputStream.Write(bytes);
        context.Response.Close();
    }
}
