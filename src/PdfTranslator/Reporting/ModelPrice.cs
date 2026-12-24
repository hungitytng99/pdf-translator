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
