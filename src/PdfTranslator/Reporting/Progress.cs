using System.Diagnostics;
using System.Globalization;

namespace PdfTranslator;

/// <summary>What the run is doing, how far it is, how long it took and what it has cost so far. One line per event, with the time since the start.</summary>
sealed class Progress(Action<string>? log, UsageReport usage)
{
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly object _lock = new();
    TimeSpan _stepStart, _lastShown;
    int _step, _done, _total, _paid;

    public void Say(string text) => log?.Invoke($"[{Clock(_clock.Elapsed)}] {text}");

    /// Starts the next of the four steps. The time of each one is kept for the summary.
    public void Step(string name, string what, int total = 0)
    {
        lock (_lock)
        {
            Close();
            (_done, _total, _paid) = (0, total, usage.Calls.Count);
            usage.Steps.Add((name, TimeSpan.Zero));
            Say($"Step {++_step}/4: {what}");
        }
    }

    /// One page is translated. The rest is estimated from the speed so far, except for batches: their pages all come at once.
    public void Page(string text, bool estimate)
    {
        lock (_lock)
        {
            _done++;
            string left = "";
            // Pages from the cache take no time. They say nothing about the others.
            if (estimate && _done >= 3 && _done < _total && usage.Calls.Count > _paid)
                left = $", about {Duration((_clock.Elapsed - _stepStart) / _done * (_total - _done))} left";
            Say($"{_done}/{_total} pages ({100 * _done / Math.Max(1, _total)}%), {Cost}{left} | {text}");
        }
    }

    /// The same for work without a request, at most one line every few seconds.
    public void Quiet()
    {
        lock (_lock)
        {
            _done++;
            if (_done < _total && _clock.Elapsed - _lastShown < TimeSpan.FromSeconds(5)) return;
            _lastShown = _clock.Elapsed;
            Say($"{_done}/{_total} pages ({100 * _done / Math.Max(1, _total)}%)");
        }
    }

    public string Cost => usage.CostUsd is { } c ? "$" + c.ToString("0.00", CultureInfo.InvariantCulture) + " so far" : $"{usage.TotalTokens:N0} tokens so far";

    public void Finish() { lock (_lock) { Close(); usage.Elapsed = _clock.Elapsed; } }

    void Close()
    {
        if (usage.Steps.Count > 0) usage.Steps[^1] = (usage.Steps[^1].Name, _clock.Elapsed - _stepStart);
        _stepStart = _lastShown = _clock.Elapsed;
    }

    static string Clock(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
    internal static string Duration(TimeSpan t) => t.TotalSeconds < 60 ? $"{Math.Max(1, (int)Math.Round(t.TotalSeconds))} s"
        : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min {t.Seconds} s" : $"{(int)t.TotalHours} h {t.Minutes} min";
}
