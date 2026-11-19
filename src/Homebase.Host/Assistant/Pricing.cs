namespace Homebase.Host.Assistant;

/// <summary>Token counts from one Claude reply's <c>usage</c>.</summary>
public sealed record TokenUsage(long Input, long Output, long CacheWrite, long CacheRead)
{
    public long Prompt => Input + CacheWrite + CacheRead;
}

/// <summary>
/// An estimate of what a reply cost, from its usage and list prices (US$ per million tokens). Requests that fail
/// or are stopped mid-stream report no usage, so they aren't counted.
/// </summary>
public static class Pricing
{
    private sealed record Rates(decimal Input, decimal Output, decimal CacheWrite, decimal CacheRead);

    private static readonly Dictionary<string, Rates> Prices = new()
    {
        ["claude-sonnet-5-5"] = new(2m, 10m, 2.5m, 0.1m),
        ["claude-sonnet-5"] = new(2m, 10m, 2.5m, 0.2m),
        ["claude-opus-5-5"] = new(4m, 20m, 5m, 0.2m),
        ["claude-opus-5"] = new(5m, 25m, 6.25m, 0.5m),
        ["claude-opus-4-8"] = new(5m, 25m, 6.25m, 0.5m),
        ["claude-haiku-5-5"] = new(0.1m, 0.5m, 0.125m, 0.01m),
    };
    private const string DefaultModel = "claude-haiku-5-5";
    /// <summary>Haiku 5.5 charges 5x for a prompt over 100K tokens ($0.50 / $2.50 per MTok).</summary>
    private const long HaikuLongPrompt = 100_000;

    public static decimal Cost(string model, TokenUsage u)
    {
        var rates = Prices.TryGetValue(model, out var r) ? r
            : Prices.FirstOrDefault(p => model.StartsWith(p.Key, StringComparison.Ordinal)).Value ?? Prices[DefaultModel];
        var tier = model.StartsWith("claude-haiku-5-5", StringComparison.Ordinal) && u.Prompt > HaikuLongPrompt ? 5m : 1m;
        return tier * (u.Input * rates.Input + u.Output * rates.Output + u.CacheWrite * rates.CacheWrite + u.CacheRead * rates.CacheRead) / 1_000_000m;
    }
}
