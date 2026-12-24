using System.Globalization;
using System.Text;

namespace PdfTranslator;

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
        static string Usd(decimal? c) => c is { } v ? "$" + v.ToString("0.0000", CultureInfo.InvariantCulture) : "unknown (this model is not in the price table)";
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
