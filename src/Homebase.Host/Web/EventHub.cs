using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Homebase.Core;

namespace Homebase.Host.Web;

public sealed record HubEvent(string Type, JsonNode Data);

/// <summary>Fans store changes, UI commands and session state out to every open browser (SSE).</summary>
public sealed class EventHub
{
    private readonly object _gate = new();
    private readonly List<Channel<HubEvent>> _clients = [];

    public void Publish(string type, object data)
    {
        var node = data as JsonNode ?? JsonSerializer.SerializeToNode(data, Json.Web)!;
        lock (_gate)
            foreach (var c in _clients) c.Writer.TryWrite(new HubEvent(type, node.DeepClone()));
    }

    public Channel<HubEvent> Subscribe()
    {
        var channel = Channel.CreateBounded<HubEvent>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
        lock (_gate) _clients.Add(channel);
        return channel;
    }

    public void Unsubscribe(Channel<HubEvent> channel)
    {
        lock (_gate) _clients.Remove(channel);
        channel.Writer.TryComplete();
    }

    public void CloseAll()
    {
        lock (_gate)
        {
            foreach (var c in _clients) c.Writer.TryComplete();
            _clients.Clear();
        }
    }
}
