using System.Text;
using Homebase.Host.Realtime;

namespace Homebase.Host.Assistant;

/// <summary>
/// Publishes one turn's events on the user's own channel, <c>/users/{id}/turns</c>:
/// <list type="bullet">
/// <item><c>turn</c> <c>{ turnId, status: "running" }</c></item>
/// <item><c>text</c> <c>{ turnId, delta }</c>, batched (about every 250 ms) rather than one message per token</item>
/// <item><c>tool</c> <c>{ turnId, id, name, input, state: "start" | "done", isError }</c></item>
/// <item><c>proposals</c> <c>{ turnId, items: [{ id, summary }] }</c></item>
/// <item><c>ui</c> <c>{ turnId, command }</c>: show_date, set_filter, highlight, for this user's view only</item>
/// <item><c>done</c> <c>{ turnId, status, error, cost, conversationCost }</c></item>
/// </list>
/// Events carry no message history; a device that missed some reloads the conversation.
/// </summary>
public sealed class TurnEvents : IAsyncDisposable
{
    private readonly IRealtimePublisher _publisher;
    private readonly string _channel;
    private readonly long _turnId;
    private readonly StringBuilder _text = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly Timer _timer;

    public static string Channel(long userId) => $"/users/{userId}/turns";

    public TurnEvents(IRealtimePublisher publisher, long userId, long turnId, TimeSpan batch)
    {
        _publisher = publisher;
        _channel = Channel(userId);
        _turnId = turnId;
        _timer = new Timer(_ => _ = FlushAsync(), null, batch, batch);
    }

    /// <summary>Called from the stream for each text delta; sent with the next batch.</summary>
    public void Text(string delta)
    {
        lock (_text) _text.Append(delta);
    }

    /// <summary>Sends any batched text, then the event, so the browser sees them in order.</summary>
    public async Task PublishAsync(string type, object data)
    {
        await FlushAsync();
        await SendAsync(type, data);
    }

    public async Task FlushAsync()
    {
        await _send.WaitAsync();
        try
        {
            string delta;
            lock (_text)
            {
                if (_text.Length == 0) return;
                delta = _text.ToString();
                _text.Clear();
            }
            await _publisher.PublishAsync(_channel, "text", new { turnId = _turnId, delta });
        }
        catch (Exception) { /* a lost batch only affects the live view; the saved message is complete */ }
        finally
        {
            _send.Release();
        }
    }

    private async Task SendAsync(string type, object data)
    {
        await _send.WaitAsync();
        try { await _publisher.PublishAsync(_channel, type, data); }
        catch (Exception) { /* devices reload the conversation when they come back */ }
        finally { _send.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _timer.DisposeAsync();
        await FlushAsync();
    }
}
