using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PdfTranslator.Tests;

/// A local stand-in for the Claude API: answers from a word list, so the tests cost nothing and send nothing.
sealed partial class FakeClaude : IDisposable
{
    public sealed record Request(string Kind, string Prompt, JsonElement Body, bool Batched);
    public sealed record Line(int Id, string Text);

    readonly HttpListener _http = new();
    readonly ConcurrentDictionary<string, JsonElement> _batches = new();
    public string Url { get; }
    public ConcurrentQueue<Request> Requests { get; } = new();

    /// Set by a test to answer differently. Null means the default reply.
    public Func<Request, object?> Reply { get; set; } = _ => null;
    public string StopReason { get; set; } = "end_turn";

    public FakeClaude()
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

    public static object Translate(IEnumerable<Line> lines, Func<string, string>? change = null)
    {
        var known = lines.ToLookup(l => Samples.French.ContainsKey(l.Text));
        return new
        {
            keep = known[false].Select(l => l.Id),
            blocks = known[true].Select(l => new { l = new[] { l.Id }, a = "l", t = (change ?? (t => t))(Samples.French[l.Text]) }),
        };
    }

    string Answer(JsonElement body, bool batched)
    {
        string prompt = body.GetProperty("messages")[0].GetProperty("content").EnumerateArray().Last().GetProperty("text").GetString()!;
        string kind = prompt.Contains("title and the bookmarks") ? "titles" : prompt.Contains("distinct text lines") ? "terms"
            : prompt.Contains("Text lines, one per row") ? "text" : "image";
        var request = new Request(kind, prompt, body, batched);
        Requests.Enqueue(request);
        return JsonSerializer.Serialize(Reply(request) ?? kind switch
        {
            "titles" => new { titles = Array.Empty<object>() },
            "terms" => new { terms = Array.Empty<object>(), labels = Array.Empty<object>() },
            "text" => Translate(Lines(prompt)),
            _ => new { items = Array.Empty<object>() },
        });
    }

    object Message(JsonElement body, string text) => new
    {
        id = "msg_1", type = "message", role = "assistant", model = body.GetProperty("model").GetString(),
        content = new[] { new { type = "text", text, citations = (object?)null } },
        stop_reason = StopReason, stop_sequence = (string?)null, usage = new { input_tokens = 1000, output_tokens = 100 },
    };

    void Handle(HttpListenerContext context)
    {
        try
        {
            string path = context.Request.Url!.AbsolutePath, method = context.Request.HttpMethod;
            if (method == "POST")
            {
                var body = JsonDocument.Parse(new StreamReader(context.Request.InputStream, Encoding.UTF8).ReadToEnd()).RootElement;
                if (!path.EndsWith("/batches")) { Stream(context, body); return; }
                string id = $"msgbatch_{_batches.Count + 1}";
                _batches[id] = body.GetProperty("requests");
                Json(context, Batch(id));
                return;
            }
            string batch = path.Split('/')[4];
            if (!_batches.TryGetValue(batch, out var requests))
                Json(context, new { type = "error", error = new { type = "not_found_error", message = "none" } }, 404);
            else if (method == "DELETE") Json(context, new { id = batch, type = "message_batch_deleted" });
            else if (!path.EndsWith("/results")) Json(context, Batch(batch));
            else
                Send(context, "application/x-jsonl", string.Concat(requests.EnumerateArray().Select(r => JsonSerializer.Serialize(new
                {
                    custom_id = r.GetProperty("custom_id").GetString(),
                    result = new { type = "succeeded", message = Message(r.GetProperty("params"), Answer(r.GetProperty("params"), true)) },
                }) + "\n")));
        }
        catch (Exception e) { try { Json(context, new { type = "error", error = new { type = "invalid_request_error", message = e.ToString() } }, 400); } catch { } }
    }

    object Batch(string id) => new
    {
        id, type = "message_batch", processing_status = "ended",
        request_counts = new { processing = 0, succeeded = _batches[id].GetArrayLength(), errored = 0, canceled = 0, expired = 0 },
        created_at = "2026-01-01T00:00:00Z", expires_at = "2026-01-02T00:00:00Z", ended_at = "2026-01-01T01:00:00Z",
        archived_at = (string?)null, cancel_initiated_at = (string?)null, results_url = $"{Url}/v1/messages/batches/{id}/results",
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
        Event("message_delta", new { type = "message_delta", delta = new { stop_reason = StopReason, stop_sequence = (string?)null }, usage = new { output_tokens = 100 } });
        Event("message_stop", new { type = "message_stop" });
        Send(context, "text/event-stream", sse.ToString());
    }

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
