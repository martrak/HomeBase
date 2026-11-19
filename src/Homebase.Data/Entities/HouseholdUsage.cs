using Homebase.Data.Shared.Entities;

namespace Homebase.Data.Entities;

/// <summary>
/// What a household's assistant use cost in one calendar month (UTC), updated after every Claude call. Checked
/// against the household's hidden ceiling before each turn and each tool round.
/// </summary>
public sealed class HouseholdUsage : IHouseholdEntity
{
    public long HouseholdId { get; set; }
    /// <summary>The first day of the month, UTC.</summary>
    public DateOnly Month { get; set; }
    public decimal CostUsd { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CacheReadTokens { get; set; }
    public long CacheWriteTokens { get; set; }
    public int Turns { get; set; }
}
