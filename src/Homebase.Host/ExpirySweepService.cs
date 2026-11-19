using Homebase.Data;
using Homebase.Host.Calendar;
using Homebase.Host.Identity;
using Homebase.Host.Logging;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Host;

/// <summary>
/// Every 10 minutes: expires stale proposals in every household that has pending ones, so open calendars update,
/// and prunes old write records. Each household runs in its own scope as the system user.
/// Locally a hosted timer; in the cloud an EventBridge Scheduler rule will call <see cref="SweepAsync"/>.
/// </summary>
public sealed class ExpirySweepService(IServiceScopeFactory scopes, ICallSiteLogger<ExpirySweepService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
            do
            {
                try { await SweepAsync(stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "Expiry sweep failed"); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { }
    }

    public async Task SweepAsync(CancellationToken ct)
    {
        List<long> households;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomebaseDbContext>();
            // Unfiltered on purpose: the system scope has no household. Only households with a pending proposal.
            households = await db.CalendarDocs.IgnoreQueryFilters()
                .Where(d => d.Kind == "proposal" && EF.Functions.JsonContains(d.Json, "{\"status\":\"pending\"}"))
                .Select(d => d.HouseholdId).Distinct().ToListAsync(ct);
            await HouseholdSync.PruneAsync(db, TimeSpan.FromDays(7), ct);
        }

        foreach (var householdId in households)
        {
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ScopedCurrentUser>().Set(null, householdId);
            var calendar = scope.ServiceProvider.GetRequiredService<CalendarContext>();
            calendar.Open(write: true);
            var expired = calendar.Proposals.ExpireStale();
            await calendar.CommitAsync(ct);
            if (expired > 0) log.LogInformation("Expired proposals: HouseholdId={HouseholdId} Count={Count}", [householdId, expired]);
        }
    }
}
