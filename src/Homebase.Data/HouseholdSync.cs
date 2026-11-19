using Microsoft.EntityFrameworkCore;

namespace Homebase.Data;

/// <summary>What changed in a household since a version a device last saw. <see cref="All"/> means the device
/// is too far behind (or new) and should reload everything.</summary>
public sealed record SyncResult(long Version, IReadOnlyList<string> Entities, bool All);

public static class HouseholdSync
{
    public static async Task<SyncResult> SinceAsync(HomebaseDbContext db, long householdId, long since, CancellationToken ct = default)
    {
        var version = await db.Households.AsNoTracking().Where(h => h.HouseholdId == householdId).Select(h => h.Version).SingleAsync(ct);
        if (since >= version) return new SyncResult(version, [], false);

        var rows = await db.HouseholdWrites.AsNoTracking()
            .Where(w => w.HouseholdId == householdId && w.Version > since)
            .OrderBy(w => w.Version).Select(w => new { w.Version, w.Entities }).ToListAsync(ct);
        // Pruned rows leave a hole: the device can't know what changed, so it reloads everything.
        var complete = rows.Count == version - since;
        var entities = rows.SelectMany(r => r.Entities.Split(',', StringSplitOptions.RemoveEmptyEntries)).Distinct().Order().ToList();
        return new SyncResult(version, entities, !complete);
    }

    /// <summary>Drops write records older than <paramref name="keep"/>; a device further behind than that reloads everything.</summary>
    public static Task<int> PruneAsync(HomebaseDbContext db, TimeSpan keep, CancellationToken ct = default)
    {
        var cutoff = DateTime.UtcNow - keep;
        return db.HouseholdWrites.IgnoreQueryFilters().Where(w => w.AtUtc < cutoff).ExecuteDeleteAsync(ct);
    }
}
