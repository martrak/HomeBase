using Homebase.Data;
using Homebase.Host.Logging;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Host.Assistant;

/// <summary>
/// Counts what each household's assistant use costs per calendar month (UTC), and holds the hidden ceiling. Not a
/// budget the family sees: it stops a hijacked or scripted account. Crossing the alert threshold is logged for the
/// operator (a CloudWatch metric and alarm in the cloud).
/// </summary>
public sealed class UsageLedger(HomebaseDbContext db, AssistantOptions options, TimeProvider clock, ICallSiteLogger<UsageLedger> log)
{
    public static DateOnly MonthOf(DateTime utc) => new(utc.Year, utc.Month, 1);

    public async Task<decimal> MonthCostAsync(long householdId, CancellationToken ct = default)
    {
        var month = MonthOf(clock.GetUtcNow().UtcDateTime);
        return await db.HouseholdUsage.IgnoreQueryFilters()
            .Where(u => u.HouseholdId == householdId && u.Month == month)
            .Select(u => (decimal?)u.CostUsd).SingleOrDefaultAsync(ct) ?? 0m;
    }

    public async Task<decimal> CeilingAsync(long householdId, CancellationToken ct = default) =>
        await db.Households.Where(h => h.HouseholdId == householdId).Select(h => h.AssistantCeilingUsd).SingleOrDefaultAsync(ct)
        ?? options.DefaultCeilingUsd;

    public async Task<bool> OverCeilingAsync(long householdId, CancellationToken ct = default)
    {
        var over = await MonthCostAsync(householdId, ct) >= await CeilingAsync(householdId, ct);
        if (over) log.LogWarning("Household reached its assistant ceiling: HouseholdId={HouseholdId}", [householdId]);
        return over;
    }

    /// <summary>Adds one Claude reply (and, for a turn's first reply, the turn) to this month's row; returns its cost.</summary>
    public async Task<decimal> RecordAsync(long householdId, string model, TokenUsage usage, bool firstOfTurn, CancellationToken ct = default)
    {
        var cost = Pricing.Cost(model, usage);
        var month = MonthOf(clock.GetUtcNow().UtcDateTime);
        var turns = firstOfTurn ? 1 : 0;
        // One statement, so concurrent turns in a household can't lose an update.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "HouseholdUsage" ("HouseholdId", "Month", "CostUsd", "InputTokens", "OutputTokens", "CacheReadTokens", "CacheWriteTokens", "Turns")
            VALUES ({householdId}, {month}, {cost}, {usage.Input}, {usage.Output}, {usage.CacheRead}, {usage.CacheWrite}, {turns})
            ON CONFLICT ("HouseholdId", "Month") DO UPDATE SET
                "CostUsd" = "HouseholdUsage"."CostUsd" + EXCLUDED."CostUsd",
                "InputTokens" = "HouseholdUsage"."InputTokens" + EXCLUDED."InputTokens",
                "OutputTokens" = "HouseholdUsage"."OutputTokens" + EXCLUDED."OutputTokens",
                "CacheReadTokens" = "HouseholdUsage"."CacheReadTokens" + EXCLUDED."CacheReadTokens",
                "CacheWriteTokens" = "HouseholdUsage"."CacheWriteTokens" + EXCLUDED."CacheWriteTokens",
                "Turns" = "HouseholdUsage"."Turns" + EXCLUDED."Turns"
            """, ct);
        var total = await MonthCostAsync(householdId, ct);
        if (total >= options.AlertUsd && total - cost < options.AlertUsd)
            log.LogWarning("Operator alert: household passed the monthly assistant alert threshold: HouseholdId={HouseholdId} Month={Month} CostUsd={CostUsd}", [householdId, month, total]);
        log.LogInformation("Claude call: HouseholdId={HouseholdId} Model={Model} Input={Input} Output={Output} CacheRead={CacheRead} CacheWrite={CacheWrite} CostUsd={CostUsd}",
            [householdId, model, usage.Input, usage.Output, usage.CacheRead, usage.CacheWrite, cost]);
        return cost;
    }
}
