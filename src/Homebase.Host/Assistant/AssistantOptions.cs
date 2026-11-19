namespace Homebase.Host.Assistant;

/// <summary>
/// How the assistant runs. The key comes from configuration as <c>ANTHROPIC_API_KEY</c>: an environment variable or
/// <c>dotnet user-secrets</c> locally, SSM in the cloud. It's never logged and never sent to the browser.
/// </summary>
public sealed class AssistantOptions
{
    public string Model { get; init; } = "claude-haiku-5-5";
    /// <summary>A calendar assistant never needs more in one round; this caps the worst case per round.</summary>
    public int MaxTokens { get; init; } = 16000;
    /// <summary>Tool rounds per message before giving up, so a confused loop can't run forever.</summary>
    public int MaxRounds { get; init; } = 25;
    public int TurnsPerHour { get; init; } = 30;
    /// <summary>The hidden monthly ceiling per household, unless the household's own setting overrides it.</summary>
    public decimal DefaultCeilingUsd { get; init; } = 25m;
    /// <summary>Above this a household's month is logged for the operator (a CloudWatch alarm in the cloud).</summary>
    public decimal AlertUsd { get; init; } = 2.5m;
    /// <summary>Text deltas are sent to the browser in batches this far apart.</summary>
    public TimeSpan TextBatch { get; init; } = TimeSpan.FromMilliseconds(250);

    public string? ApiKey { get; init; }
    public bool Configured => !string.IsNullOrWhiteSpace(ApiKey);

    public const string NotConfigured = "The assistant isn't set up: set ANTHROPIC_API_KEY and restart.";
    public const string Paused = "The assistant is paused for your household; we've been notified.";

    public static AssistantOptions From(IConfiguration config) => new() { ApiKey = config["ANTHROPIC_API_KEY"] };
}
