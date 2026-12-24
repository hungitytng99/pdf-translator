using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace PdfTranslator;

/// <summary>
/// Translations of earlier pages and of earlier runs, kept in a file by the exact text they translate. A page asks the model
/// only for what is not in it, so the next version of a document costs what has changed. Only whole blocks are taken, with
/// all their lines close together as they were; nothing is put together from pieces, and nothing that only looks alike is used.
/// One line of the file is one block, so the file can be read, corrected and shortened by hand.
/// </summary>
sealed class TranslationMemory
{
    /// <param name="S">which language, model and glossary it is for</param>
    /// <param name="K">the lines of the source, without spaces</param>
    /// <param name="A">alignment</param>
    /// <param name="T">the translation, or nothing for text that stays as it is</param>
    sealed record Entry(string S, string[] K, string A, string T);

    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    readonly string _file, _scope;
    readonly Action<string> _say;
    readonly Dictionary<string, List<Entry>> _byFirstLine = [];
    readonly HashSet<string> _known = [];
    readonly object _lock = new();
    bool _writeFailed;
    int _reused, _pages, _added;

    public TranslationMemory(string file, TranslateOptions options, string language, string model, Action<string> say)
    {
        (_file, _say) = (Path.GetFullPath(file), say);
        // A translation made for another language, by another model or under another glossary is not the one that was asked for.
        _scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', language, options.SourceLanguage, model, options.Glossary))))[..12].ToLowerInvariant();
        if (!File.Exists(_file)) return;
        int unreadable = 0, loaded = 0;
        string[] rows;
        try { rows = File.ReadAllLines(_file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new TranslationException($"Could not read the translation memory {_file}: {e.Message}"); }
        foreach (string row in rows.Where(r => r.Length > 0))
        {
            Entry? entry = null;
            try { entry = JsonSerializer.Deserialize<Entry>(row, Json); } catch (JsonException) { }
            if (entry is not { S: not null, K.Length: > 0, A: not null, T: not null } || entry.K.Any(k => string.IsNullOrEmpty(k))) { unreadable++; continue; }
            if (entry.S == _scope && Keep(entry)) loaded++;
        }
        say($"translation memory: {loaded} block(s) for this language, model and glossary in {Path.GetFileName(_file)}"
            + (unreadable > 0 ? $", {unreadable} line(s) that cannot be read were skipped" : ""));
    }

    /// The first translation of a text stays: one text has one translation in the whole document.
    bool Keep(Entry entry)
    {
        if (!_known.Add(string.Join('\n', entry.K))) return false;
        if (!_byFirstLine.TryGetValue(entry.K[0], out var list)) _byFirstLine[entry.K[0]] = list = [];
        list.Add(entry);
        return true;
    }

    /// <summary>The blocks among these lines that were translated before.</summary>
    public List<TextBlockResult> Find(IReadOnlyList<Line> lines, IReadOnlyList<int> ids)
    {
        List<Entry> candidates;
        lock (_lock) candidates = ids.Select(i => PageParts.Key(lines[i])).Distinct().SelectMany(k => _byFirstLine.GetValueOrDefault(k, [])).ToList();
        var found = PageParts.Find(lines, candidates.Select(e => (e.K, e.A, e.T)), ids);
        if (found.Count > 0)
        {
            Interlocked.Add(ref _reused, found.Count);
            Interlocked.Increment(ref _pages);
        }
        return found;
    }

    /// <summary>Remembers the blocks of a finished page. What has style tags belongs to its page, and what failed a check is not passed on.</summary>
    public void Add(IReadOnlyList<Line> lines, IEnumerable<TextBlockResult> blocks)
    {
        var rows = new List<string>();
        lock (_lock)
        {
            foreach (var block in blocks)
            {
                if (block.Lines.Length == 0 || block.Lines.Any(i => i < 0 || i >= lines.Count) || block.Text.Contains("<s") || block.Text.Contains("<f")) continue;
                string source = string.Join(" ", block.Lines.Select(i => lines[i].Text));
                // Without a translation: the model said that the line stays as it is.
                if (!source.Any(char.IsLetter) || block.Text.Length > 0 && (!block.Text.Any(char.IsLetter) || !PageComposer.SameNumbers(source, block.Text))) continue;
                var entry = new Entry(_scope, block.Lines.Select(i => PageParts.Key(lines[i])).ToArray(), block.Align, block.Text);
                if (entry.K.Any(k => k.Length == 0) || !Keep(entry)) continue;
                rows.Add(JsonSerializer.Serialize(entry, Json));
            }
            if (rows.Count == 0) return;
            _added += rows.Count;
            if (_writeFailed) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.AppendAllLines(_file, rows);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _writeFailed = true;
                _say($"Could not write the translation memory {_file}: {e.Message}. This run goes on without adding to it.");
            }
        }
    }

    public string Summary => $"translation memory: {_reused} block(s) on {_pages} page(s) taken from it, {_added} new block(s) {(_writeFailed ? "not written" : "added")}";
}
