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
    /// <summary>
    /// Messages a person can send in an hour (<c>Assistant:TurnsPerHour</c>). Notes from the app (review results) don't
    /// count. The monthly ceiling is what limits spend; this only stops a runaway client.
    /// </summary>
    public int TurnsPerHour { get; init; } = 100;
    /// <summary>The hidden monthly ceiling per household, unless the household's own setting overrides it.</summary>
    public decimal DefaultCeilingUsd { get; init; } = 25m;
    /// <summary>Above this a household's month is logged for the operator (a CloudWatch alarm in the cloud).</summary>
    public decimal AlertUsd { get; init; } = 2.5m;
    /// <summary>Text deltas are sent to the browser in batches this far apart.</summary>
    public TimeSpan TextBatch { get; init; } = TimeSpan.FromMilliseconds(250);
    /// <summary>A conversation idle this long is over: the pane shows the end divider and the next message starts a fresh chat.</summary>
    public TimeSpan IdleEndAfter { get; init; } = TimeSpan.FromMinutes(15);

    public string? ApiKey { get; init; }
    /// <summary>
    /// The cloud's API Lambda: the key is readable only by the turn worker (<c>Assistant:KeyOnWorker</c>), so the API
    /// takes the assistant as set up and the worker reports a missing key on the turn.
    /// </summary>
    public bool KeyOnWorker { get; init; }
    public bool Configured => KeyOnWorker || !string.IsNullOrWhiteSpace(ApiKey);
    /// <summary>
    /// Whether the chat pane shows the conversation's estimated cost (<c>Assistant:ShowCost</c>, default on). The
    /// cloud turns it off: the people using it there aren't the ones paying for Claude.
    /// </summary>
    public bool ShowCost { get; init; } = true;

    public const string NotConfigured = "The assistant isn't set up: set ANTHROPIC_API_KEY and restart.";
    public const string Paused = "The assistant is paused for your household; we've been notified.";

    public static AssistantOptions From(IConfiguration config) => new()
    {
        ApiKey = config["ANTHROPIC_API_KEY"],
        KeyOnWorker = string.Equals(config["Assistant:KeyOnWorker"], "true", StringComparison.OrdinalIgnoreCase),
        ShowCost = !string.Equals(config["Assistant:ShowCost"], "false", StringComparison.OrdinalIgnoreCase),
        TurnsPerHour = int.TryParse(config["Assistant:TurnsPerHour"], out var perHour) && perHour > 0 ? perHour : 100,
        IdleEndAfter = IdleEndOverride(config) ?? TimeSpan.FromMinutes(15),
    };

    /// <summary>
    /// Development only, for trying the idle ending without waiting: <c>Assistant:IdleEndMinutes</c> (user secrets or
    /// an environment variable, e.g. 1). Ignored elsewhere, so the real app always uses 15 minutes.
    /// </summary>
    private static TimeSpan? IdleEndOverride(IConfiguration config)
    {
        if (!string.Equals(config[HostDefaults.EnvironmentKey], Environments.Development, StringComparison.OrdinalIgnoreCase)) return null;
        return double.TryParse(config["Assistant:IdleEndMinutes"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var m) && m > 0
            ? TimeSpan.FromMinutes(m) : null;
    }
}
