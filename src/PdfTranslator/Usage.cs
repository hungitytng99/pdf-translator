using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PdfTranslator;

/// <summary>USD per million tokens. CacheWrite is the 5-minute cache, the only one this tool uses.</summary>
public sealed record ModelPrice(decimal Input, decimal Output, decimal CacheWrite, decimal CacheRead)
{
    /// <summary>List prices for short prompts on 2026-12-24. Update them here, or from code when you have a negotiated price.
    /// https://platform.claude.com/docs/en/about-claude/pricing
    /// https://developers.openai.com/api/docs/pricing
    /// https://ai.google.dev/gemini-api/docs/pricing</summary>
    public static Dictionary<string, ModelPrice> Table { get; } = new()
    {
        ["claude-fable-5-2"] = new(8m, 40m, 10m, 0.20m),
        ["claude-fable-5-1"] = new(10m, 50m, 12.50m, 0.25m),
        ["claude-fable-5"] = new(10m, 50m, 12.50m, 1m),
        ["claude-opus-5-6"] = new(4m, 20m, 5m, 0.20m),
        ["claude-opus-5-5"] = new(4m, 20m, 5m, 0.20m),
        ["claude-opus-5"] = new(5m, 25m, 6.25m, 0.50m),
        ["claude-opus-4-8"] = new(5m, 25m, 6.25m, 0.50m),
        ["claude-opus-4-7"] = new(5m, 25m, 6.25m, 0.50m),
        ["claude-opus-4-6"] = new(5m, 25m, 6.25m, 0.50m),
        ["claude-sonnet-5-6"] = new(2m, 10m, 2.50m, 0.10m),
        ["claude-sonnet-5-5"] = new(2m, 10m, 2.50m, 0.10m),
        ["claude-sonnet-5"] = new(2m, 10m, 2.50m, 0.20m),
        ["claude-sonnet-4-6"] = new(3m, 15m, 3.75m, 0.30m),
        ["claude-haiku-5-5"] = new(0.10m, 0.50m, 0.125m, 0.01m), // prompts up to 100K tokens; one page stays far below
        ["claude-haiku-4-5"] = new(1m, 5m, 1.25m, 0.10m),

        ["gpt-6.3-astra"] = new(8m, 40m, 10m, 0.40m),
        ["gpt-6.2-sol"] = new(2m, 10m, 2.50m, 0.10m),
        ["gpt-6.1-terra"] = new(1m, 5m, 1.25m, 0.05m),
        ["gpt-6-luna"] = new(0.10m, 0.50m, 0.125m, 0.01m),

        ["gemini-4-carbon"] = new(4m, 20m, 4m, 0.20m),
        ["gemini-4-neon"] = new(3m, 15m, 3m, 0.15m),
        ["gemini-3.8-flash"] = DateTime.UtcNow.Year < 2027 ? new(0.75m, 3.75m, 0.75m, 0.075m) : new(1.50m, 7.50m, 1.50m, 0.15m), // introductory price in 2026
        ["gemini-3.5-flash-lite"] = new(0.30m, 2.50m, 0.30m, 0.03m),
    };

    public static ModelPrice? Find(string model) => Table.GetValueOrDefault(Regex.Replace(model, @"-(\d{8}|\d{4}-\d{2}-\d{2})$", ""));
}

/// <summary>One attempt of one model. A page that is declined and retried on another model gives two.</summary>
public sealed record ModelCall(DateTime Time, string Name, string Model, long Input, long CacheWrite, long CacheRead, long Output, bool Batch = false)
{
    /// <summary>Null when the model is not in the price table. Batches cost half.</summary>
    public decimal? CostUsd => ModelPrice.Find(Model) is { } p
        ? (Batch ? 0.5m : 1m) * (Input * p.Input + CacheWrite * p.CacheWrite + CacheRead * p.CacheRead + Output * p.Output) / 1_000_000m
        : null;
}

/// <summary>What was used so far. Filled while the pages run, so it is also right after an error.</summary>
public sealed class UsageReport
{
    readonly List<ModelCall> _calls = [];
    int _cached;

    /// <summary>How long the whole file took, and each step of it.</summary>
    public TimeSpan Elapsed { get; internal set; }
    public List<(string Name, TimeSpan Time)> Steps { get; } = [];

    public IReadOnlyList<ModelCall> Calls { get { lock (_calls) return _calls.ToArray(); } }
    /// <summary>Replies taken from the cache on disk, which cost nothing.</summary>
    public int CachedReplies => _cached;
    public long InputTokens => Calls.Sum(c => c.Input + c.CacheWrite + c.CacheRead);
    public long OutputTokens => Calls.Sum(c => c.Output);
    public long TotalTokens => InputTokens + OutputTokens;
    /// <summary>Estimate at list price. Null when a model has no known price.</summary>
    public decimal? CostUsd => Calls.Any(c => c.CostUsd is null) ? null : Calls.Sum(c => c.CostUsd!.Value);

    internal void Add(ModelCall call) { lock (_calls) _calls.Add(call); }
    internal void AddCached() => Interlocked.Increment(ref _cached);

    /// <summary>Appends one row per call, so the file holds every run of the document.</summary>
    internal void AppendCsv(string path)
    {
        var calls = Calls;
        if (calls.Count == 0) return;
        var csv = new StringBuilder();
        if (!File.Exists(path)) csv.AppendLine("time,call,model,input_tokens,cache_write_tokens,cache_read_tokens,output_tokens,cost_usd");
        foreach (var c in calls)
            csv.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{c.Time:yyyy-MM-dd HH:mm:ss},{c.Name}{(c.Batch ? " (batch)" : "")},{c.Model},{c.Input},{c.CacheWrite},{c.CacheRead},{c.Output},{c.CostUsd}"));
        File.AppendAllText(path, csv.ToString());
    }

    public override string ToString()
    {
        static string N(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
        static string Usd(decimal? c) => c is { } v ? "$" + v.ToString("0.0000", CultureInfo.InvariantCulture) : "unknown (model not in the price table, see Usage.cs)";
        var text = new StringBuilder($"Tokens: {N(TotalTokens)} ({N(InputTokens)} in, {N(OutputTokens)} out)");
        if (CachedReplies > 0) text.Append($", {CachedReplies} reply(ies) reused from cache for free");
        text.Append($"\nCost: {Usd(CostUsd)}");
        var models = Calls.GroupBy(c => c.Model).ToList();
        if (models.Count > 1)
            foreach (var m in models)
                text.Append($"\n  {m.Key}: {N(m.Sum(c => c.Input + c.CacheWrite + c.CacheRead))} in, {N(m.Sum(c => c.Output))} out, {Usd(m.Any(c => c.CostUsd is null) ? null : m.Sum(c => c.CostUsd))}");
        text.Append($"\nTime: {Progress.Duration(Elapsed)}");
        if (Steps.Count > 1) text.Append($" ({string.Join(", ", Steps.Select(s => $"{s.Name} {Progress.Duration(s.Time)}"))})");
        return text.ToString();
    }
}
