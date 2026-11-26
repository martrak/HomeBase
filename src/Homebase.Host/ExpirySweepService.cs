using Homebase.Data;
using Homebase.Data.Entities;
using Homebase.Host.Calendar;
using Homebase.Host.Files;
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

    /// <summary>
    /// A turn whose worker died (a Lambda timeout, or a crash) would stay running and block the person's next message.
    /// Turns can't run longer than the worker's 15-minute timeout, so anything older than 20 minutes is abandoned.
    /// </summary>
    private async Task FailAbandonedTurnsAsync(HomebaseDbContext db, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.AddMinutes(-20);
        var n = await db.AssistantTurns.IgnoreQueryFilters()
            .Where(t => (t.Status == TurnStatus.Queued || t.Status == TurnStatus.Running) && t.CreatedAtUtc < cutoff)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Status, TurnStatus.Failed)
                .SetProperty(t => t.Error, "This reply didn't finish. Try again.")
                .SetProperty(t => t.FinishedAtUtc, DateTime.UtcNow), ct);
        if (n > 0) log.LogWarning("Marked abandoned turns failed: Count={Count}", [n]);
    }

    public async Task SweepAsync(CancellationToken ct)
    {
        List<long> households;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomebaseDbContext>();
            // Unfiltered on purpose: the system scope has no household. Households with a pending proposal or a live file.
            var withProposals = db.CalendarDocs.IgnoreQueryFilters()
                .Where(d => d.Kind == "proposal" && EF.Functions.JsonContains(d.Json, "{\"status\":\"pending\"}"))
                .Select(d => d.HouseholdId);
            var withFiles = db.Imports.IgnoreQueryFilters().Where(i => i.Status != ImportStatus.Deleted).Select(i => i.HouseholdId);
            households = await withProposals.Union(withFiles).Distinct().ToListAsync(ct);
            await HouseholdSync.PruneAsync(db, TimeSpan.FromDays(7), ct);
            await FailAbandonedTurnsAsync(db, ct);
        }

        foreach (var householdId in households)
        {
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ScopedCurrentUser>().Set(null, householdId);
            var calendar = scope.ServiceProvider.GetRequiredService<CalendarContext>();
            calendar.Open(write: true);
            var expired = calendar.Proposals.ExpireStale();
            var (pending, any) = ImportService.ReferencedBy(calendar.Store.Proposals);
            await scope.ServiceProvider.GetRequiredService<ImportService>().ApplyRetentionAsync(pending, any, DateTime.UtcNow, ct);
            await calendar.CommitAsync(ct);
            if (expired > 0) log.LogInformation("Expired proposals: HouseholdId={HouseholdId} Count={Count}", [householdId, expired]);
        }
    }
}
