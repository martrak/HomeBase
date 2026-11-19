using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Homebase.Core;
using Homebase.Data;

namespace Homebase.Host.Realtime;

public sealed record RealtimeMessage(string Type, JsonNode Data);

/// <summary>
/// Publishes a message to a channel: <c>/households/{id}</c> (a write changed something) or
/// <c>/users/{id}/turns</c> (the assistant's streamed turns, M4). In the cloud this is an AppSync Events POST;
/// locally it's <see cref="LocalRealtimeHub"/>.
/// </summary>
public interface IRealtimePublisher
{
    Task PublishAsync(string channel, string type, object data, CancellationToken ct = default);
}

/// <summary>Tells a household's open devices after a write commits. Only a signal: devices then fetch
/// <c>/api/sync?since=</c>, so a lost message only delays an update.</summary>
public interface IChangeNotifier
{
    Task NotifyAsync(HouseholdChange change, CancellationToken ct = default);
}

public sealed class RealtimeChangeNotifier(IRealtimePublisher publisher, ILogger<RealtimeChangeNotifier> logger) : IChangeNotifier
{
    public static string HouseholdChannel(long householdId) => $"/households/{householdId}";

    public async Task NotifyAsync(HouseholdChange change, CancellationToken ct = default)
    {
        try
        {
            await publisher.PublishAsync(HouseholdChannel(change.HouseholdId), "changed", new { version = change.Version, entities = change.Entities }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Devices catch up on their next sync; never fail a committed write over a missed signal.
            logger.LogWarning(ex, "Change notification failed: HouseholdId={HouseholdId} Version={Version}", change.HouseholdId, change.Version);
        }
    }
}

/// <summary>
/// The local stand-in for AppSync Events: in-process channels, served to browsers as server-sent events at
/// <c>GET /api/realtime?channel=…</c>. Channel access is checked by the endpoint, with the same rules as the
/// cloud's realtime authorizer.
/// </summary>
public sealed class LocalRealtimeHub : IRealtimePublisher
{
    private readonly object _gate = new();
    private readonly Dictionary<string, List<Channel<RealtimeMessage>>> _subscribers = new(StringComparer.Ordinal);

    public Task PublishAsync(string channel, string type, object data, CancellationToken ct = default)
    {
        var node = data as JsonNode ?? JsonSerializer.SerializeToNode(data, Json.Web)!;
        lock (_gate)
        {
            if (_subscribers.TryGetValue(channel, out var list))
                foreach (var c in list) c.Writer.TryWrite(new RealtimeMessage(type, node.DeepClone()));
        }
        return Task.CompletedTask;
    }

    public Channel<RealtimeMessage> Subscribe(string channel)
    {
        var c = Channel.CreateBounded<RealtimeMessage>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
        lock (_gate)
        {
            if (!_subscribers.TryGetValue(channel, out var list)) _subscribers[channel] = list = [];
            list.Add(c);
        }
        return c;
    }

    public void Unsubscribe(string channel, Channel<RealtimeMessage> c)
    {
        lock (_gate)
        {
            if (_subscribers.TryGetValue(channel, out var list))
            {
                list.Remove(c);
                if (list.Count == 0) _subscribers.Remove(channel);
            }
        }
        c.Writer.TryComplete();
    }

    public void CloseAll()
    {
        lock (_gate)
        {
            foreach (var c in _subscribers.Values.SelectMany(l => l)) c.Writer.TryComplete();
            _subscribers.Clear();
        }
    }
}
