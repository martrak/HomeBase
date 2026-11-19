using System.Collections.Concurrent;
using System.Threading.Channels;
using Homebase.Data;
using Homebase.Data.Entities;
using Homebase.Host.Identity;
using Homebase.Host.Logging;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Host.Assistant;

/// <summary>A queued assistant turn: who it's for and which turn row to run.</summary>
public sealed record TurnJob(long TurnId, long UserId, long HouseholdId);

/// <summary>Where the API puts a turn for the assistant worker. SQS in the cloud; locally <see cref="ChannelTurnQueue"/>.</summary>
public interface ITurnQueue
{
    ValueTask EnqueueAsync(TurnJob job, CancellationToken ct = default);
}

/// <summary>
/// The local stand-in for SQS: a bounded in-process channel read by <see cref="TurnWorker"/>. Queued turns are lost
/// if the host stops; the worker marks them failed on the next start.
/// </summary>
public sealed class ChannelTurnQueue : ITurnQueue
{
    private readonly Channel<TurnJob> _channel = Channel.CreateBounded<TurnJob>(new BoundedChannelOptions(100) { SingleReader = false });

    public ChannelReader<TurnJob> Reader => _channel.Reader;

    public ValueTask EnqueueAsync(TurnJob job, CancellationToken ct = default) => _channel.Writer.WriteAsync(job, ct);
}

/// <summary>
/// Lets the stop button reach a running turn at once. The turn row's <c>CancelRequested</c> flag is the record
/// (and what the cloud worker polls); this only makes the local worker notice mid-stream instead of at the next round.
/// </summary>
public sealed class TurnCancellations
{
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _running = new();

    public CancellationTokenSource Register(long turnId, CancellationToken stopping)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        _running[turnId] = cts;
        return cts;
    }

    public void Unregister(long turnId)
    {
        if (_running.TryRemove(turnId, out var cts)) cts.Dispose();
    }

    public void Cancel(long turnId)
    {
        if (_running.TryGetValue(turnId, out var cts))
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }
}

/// <summary>
/// Runs queued turns: the local equivalent of the cloud's <c>AssistantTurnEntryPoint</c> Lambda. Each turn gets its
/// own scope acting as the user whose turn it is, and calls the same <see cref="AssistantTurnProcessor"/>.
/// Turns run one at a time.
/// </summary>
public sealed class TurnWorker(ChannelTurnQueue queue, IServiceScopeFactory scopes, ICallSiteLogger<TurnWorker> log, ILogger<TurnWorker> scopeLog) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await FailLeftoversAsync(stoppingToken);
        try
        {
            await foreach (var job in queue.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    scope.ServiceProvider.GetRequiredService<ScopedCurrentUser>().Set(job.UserId, job.HouseholdId);
                    using (scopeLog.BeginScope(new Dictionary<string, object> { ["TurnId"] = job.TurnId, ["UserId"] = job.UserId, ["HouseholdId"] = job.HouseholdId }))
                        await scope.ServiceProvider.GetRequiredService<AssistantTurnProcessor>().RunAsync(job, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    log.LogError(ex, "Assistant turn crashed: TurnId={TurnId}", [job.TurnId]);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Turns that were queued or running when the host stopped can't be resumed: mark them failed.</summary>
    private async Task FailLeftoversAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomebaseDbContext>();
            var n = await db.AssistantTurns.IgnoreQueryFilters()
                .Where(t => t.Status == TurnStatus.Queued || t.Status == TurnStatus.Running)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.Status, TurnStatus.Failed)
                    .SetProperty(t => t.Error, "The app restarted before this reply finished.")
                    .SetProperty(t => t.FinishedAtUtc, DateTime.UtcNow), ct);
            if (n > 0) log.LogWarning("Marked unfinished turns failed after a restart: Count={Count}", [n]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Couldn't mark unfinished turns failed");
        }
    }
}
