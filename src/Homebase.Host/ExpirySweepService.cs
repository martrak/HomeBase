using Homebase.Core;
using Homebase.Host.Logging;

namespace Homebase.Host;

/// <summary>
/// Proposals expire when their event starts or after N days; sweep every 10 minutes so open calendars update.
/// Locally a hosted timer; in the cloud an EventBridge Scheduler rule will call the same sweep.
/// </summary>
public sealed class ExpirySweepService(ProposalService proposals, ICallSiteLogger<ExpirySweepService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
            do
            {
                try { proposals.ExpireStale(); }
                catch (Exception ex) { log.LogWarning(ex, "Expiry sweep failed"); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { }
    }
}
