using Anthropic;
using Anthropic.Models.Messages;

namespace Homebase.Host.Assistant;

/// <summary>
/// One streamed Claude request. A seam so the turn loop can be tested against a fake; the real one is the
/// official SDK's <c>Messages.CreateStreaming</c>.
/// </summary>
public interface IClaudeClient
{
    /// <summary>Streams one request, calling <paramref name="onText"/> with each text delta, and returns the whole reply.</summary>
    Task<Message> StreamAsync(MessageCreateParams request, Action<string> onText, CancellationToken ct);
}

public sealed class AnthropicClaudeClient(AssistantOptions options) : IClaudeClient
{
    private readonly AnthropicClient _client = new() { ApiKey = options.ApiKey };

    public async Task<Message> StreamAsync(MessageCreateParams request, Action<string> onText, CancellationToken ct)
    {
        return await Tap(_client.Messages.CreateStreaming(request, ct), onText).Aggregate();
    }

    private static async IAsyncEnumerable<RawMessageStreamEvent> Tap(IAsyncEnumerable<RawMessageStreamEvent> events, Action<string> onText)
    {
        await foreach (var ev in events)
        {
            if (ev.TryPickContentBlockDelta(out var delta) && delta.Delta.TryPickText(out var text)) onText(text.Text);
            yield return ev;
        }
    }
}
