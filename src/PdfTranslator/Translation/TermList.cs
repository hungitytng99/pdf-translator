using System.Text;
using System.Text.RegularExpressions;

namespace PdfTranslator;

/// <summary>One fixed translation for each recurring term, and a check whether the pages use it.</summary>
/// <param name="glossary">the user's own terms, which win</param>
sealed class TermList(string? glossary, Progress progress)
{
    IReadOnlyList<Term> _terms = [];
    readonly Dictionary<Term, SortedSet<int>> _offTerms = [];

    public async Task CollectAsync(ModelTranslator model, DocumentFacts facts, string output, CancellationToken ct)
    {
        var distinct = facts.Texts.Where(t => t.Count(char.IsLetter) > 1).Distinct().ToList();
        if (distinct.Count < 30) return; // a page or two stay consistent without it
        var text = new StringBuilder();
        foreach (string line in distinct)
            if (text.Length < 200_000) text.AppendLine(line);
        var taken = (glossary ?? "").Split('\n').Select(l => Plain(l.Split('=')[0])).ToHashSet();
        // Dense pages are translated in parts, so a cell that says "None" twenty times needs one answer before that.
        var labels = facts.Texts.Select(t => t.Trim()).Where(t => t.Length is > 1 and <= 30 && t.Any(char.IsLetter)).GroupBy(t => t)
            .Where(g => g.Count() >= 3).OrderByDescending(g => g.Count()).Take(80).Select(g => g.Key).ToHashSet();
        var reply = await model.CollectTermsAsync(text.ToString(), string.Join('\n', labels), ct);
        model.Labels = (reply.Labels ?? []).Where(t => labels.Contains(t.Source) && !taken.Contains(Plain(t.Source)) && t.Target.Trim().Length is > 0 and <= 60 && !t.Target.Contains('\n'))
            .DistinctBy(t => t.Source).ToList();

        // Only terms that really recur, once each. The user's own glossary wins.
        string all = string.Join('\n', facts.Texts.Select(Plain));
        model.Terms = reply.Terms.Where(t => t.Source.Length is > 1 and <= 60 && t.Target.Trim().Length is > 0 and <= 80 && !(t.Source + t.Target).Contains('\n')
            && Regex.Count(all, Regex.Escape(Plain(t.Source))) >= 2 && taken.Add(Plain(t.Source))).Take(80).ToList();
        _terms = model.Terms;
        if (_terms.Count == 0) return;
        string file = output + ".glossary.txt";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        await File.WriteAllLinesAsync(file, _terms.Select(t => $"{t.Source} = {t.Target}"), ct);
        progress.Say($"{_terms.Count} recurring terms: {file}");
    }

    /// "valve" inside "safety valve": only the longest term counts.
    public void Check(int page, string source, string result)
    {
        (source, result) = (Plain(source), Plain(result));
        if (source == result) return;
        var present = _terms.Where(t => HasTerm(source, Plain(t.Source))).ToList();
        foreach (var term in present.Where(t => !Uses(result, Plain(t.Target)) && !present.Any(o => o != t && Plain(o.Source).Contains(Plain(t.Source)))))
        {
            if (!_offTerms.TryGetValue(term, out var where)) _offTerms[term] = where = [];
            where.Add(page);
        }
    }

    public void Report(ReviewList review)
    {
        foreach (var (term, where) in _offTerms.OrderByDescending(t => t.Value.Count))
            review.Add($"Term \"{term.Source}\" is not always \"{term.Target}\": page {string.Join(", ", where)}.");
    }

    /// As whole words, not "art" inside "part". Japanese and Chinese have no spaces to go by.
    static bool HasTerm(string text, string term) =>
        term.Any(c => c >= 0x2E80) ? text.Contains(term) : Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(term)}(?![\p{{L}}\p{{N}}])");

    /// "inspected" and "inspections" both count as "inspection": only the start of each word has to match.
    static bool Uses(string text, string target) =>
        text.Contains(target) || Regex.Matches(target, @"[\p{L}\p{N}]+").Select(m => m.Value).All(w => text.Contains(w.Length > 5 ? w[..Math.Max(5, w.Length * 2 / 3)] : w));

    static string Plain(string s) => Regex.Replace(s.Normalize(NormalizationForm.FormKC), @"\s+", " ").Trim().ToLowerInvariant();
}
