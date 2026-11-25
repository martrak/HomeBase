using Homebase.Core;
using Homebase.Data;
using Homebase.Data.Entities;
using Homebase.Host.Calendar;
using Homebase.Host.Identity;
using Homebase.Host.Logging;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Host.Notifications;

/// <summary>
/// Every minute: for each person with a device and notifications on, works out what's due in their household
/// (<see cref="Homebase.Core.Notifications.Due"/>), records it so it goes once, and pushes it to their devices. Each household
/// runs in its own scope as the system user. Old records are pruned.
/// Locally a hosted timer; in the cloud an EventBridge Scheduler rule calls <see cref="RunAsync"/> every minute
/// (see "Web push" in CLOUD_PWA_PLAN.md, phase 4).
/// </summary>
public sealed class NotificationWorker(IServiceScopeFactory scopes, ICallSiteLogger<NotificationWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            do
            {
                try { await RunAsync(stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "Notification run failed"); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        List<HouseholdMembership> people;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomebaseDbContext>();
            people = await db.HouseholdMemberships.AsNoTracking()
                // Everyone with a device: event reminders go out whatever the morning and leave settings are.
                .Where(m => db.PushSubscriptions.Any(s => s.UserId == m.UserId))
                .ToListAsync(ct);
            var cutoff = DateTime.UtcNow.AddDays(-3);
            await db.NotificationsSent.IgnoreQueryFilters().Where(n => n.SentAtUtc < cutoff).ExecuteDeleteAsync(ct);
        }

        foreach (var household in people.GroupBy(m => m.HouseholdId))
        {
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ScopedCurrentUser>().Set(null, household.Key);
            var store = scope.ServiceProvider.GetRequiredService<CalendarContext>().Open(write: false);
            var db = scope.ServiceProvider.GetRequiredService<HomebaseDbContext>();
            var push = scope.ServiceProvider.GetRequiredService<PushService>();
            var now = store.Clock.Now;
            foreach (var m in household)
            {
                var memberId = m.MemberId is not null && store.Members.Any(x => x.Id == m.MemberId) ? m.MemberId : null;
                foreach (var notice in Homebase.Core.Notifications.Due(store, now, memberId, m.MorningSummaryAt, m.LeaveReminderMinutes))
                {
                    if (await db.NotificationsSent.AnyAsync(n => n.UserId == m.UserId && n.Key == notice.Key, ct)) continue;
                    // Recorded before sending: a send that fails isn't retried every minute.
                    db.NotificationsSent.Add(new NotificationSent { HouseholdId = household.Key, UserId = m.UserId, Key = notice.Key, SentAtUtc = DateTime.UtcNow });
                    await db.SaveChangesAsync(ct);
                    if (notice.Silent) continue;
                    var sent = await push.SendAsync(m.UserId, new { title = notice.Title, body = notice.Body, tag = notice.Tag, url = "/" }, notice.TtlSeconds, notice.Urgent, ct);
                    log.LogInformation("Notification sent: HouseholdId={HouseholdId} UserId={UserId} Key={Key} Devices={Devices}", [household.Key, m.UserId, notice.Key, sent]);
                }
            }
        }
    }
}
