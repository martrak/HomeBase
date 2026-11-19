using System.Text.Json.Nodes;
using Anthropic.Models.Messages;
using Homebase.Host.Assistant;

namespace Homebase.Data.Tests;

/// <summary>Stands in for the Claude API: each test scripts the replies and reads back the requests.</summary>
public sealed class FakeClaude : IClaudeClient
{
    private readonly object _gate = new();
    public List<MessageCreateParams> Requests { get; } = [];
    /// <summary>The reply to request number n (0-based).</summary>
    public Func<int, Message> Reply { get; set; } = _ => Text("OK");
    /// <summary>Runs before a reply is returned, e.g. to press stop mid-turn.</summary>
    public Func<int, Task>? Before { get; set; }

    public void Reset()
    {
        lock (_gate) Requests.Clear();
        Reply = _ => Text("OK");
        Before = null;
    }

    public async Task<Message> StreamAsync(MessageCreateParams request, Action<string> onText, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int n;
        lock (_gate) { n = Requests.Count; Requests.Add(request); }
        if (Before is not null) await Before(n);
        var reply = Reply(n);
        foreach (var block in reply.Content)
            if (block.TryPickText(out var text)) onText(text.Text);
        return reply;
    }

    public static Message Make(string stopReason, JsonArray content, long input = 100, long output = 20) =>
        Message.FromRawUnchecked(Conversations.ToRaw(new JsonObject
        {
            ["id"] = $"msg_{Guid.NewGuid():N}",
            ["type"] = "message",
            ["role"] = "assistant",
            ["model"] = "claude-haiku-5-5",
            ["content"] = content,
            ["stop_reason"] = stopReason,
            ["stop_sequence"] = null,
            ["usage"] = new JsonObject
            {
                ["input_tokens"] = input,
                ["output_tokens"] = output,
                ["cache_creation_input_tokens"] = 0,
                ["cache_read_input_tokens"] = 0,
            },
        }));

    public static Message Text(string text) =>
        Make("end_turn", [new JsonObject { ["type"] = "text", ["text"] = text }]);

    public static Message Tools(params (string Name, JsonObject Input)[] calls) => ToolsCosting(100, calls);

    public static Message ToolsCosting(long inputTokens, params (string Name, JsonObject Input)[] calls)
    {
        var content = new JsonArray { new JsonObject { ["type"] = "thinking", ["thinking"] = "", ["signature"] = "sig" } };
        foreach (var (name, input) in calls)
            content.Add(new JsonObject { ["type"] = "tool_use", ["id"] = $"toolu_{Guid.NewGuid():N}", ["name"] = name, ["input"] = input });
        return Make("tool_use", content, inputTokens);
    }

    public static Message Refusal() => Make("refusal", []);
}

/// <summary>The real clock unless a test sets <see cref="Now"/>.</summary>
public sealed class TestClock : TimeProvider
{
    public DateTimeOffset? Now { get; set; }
    public override DateTimeOffset GetUtcNow() => Now ?? base.GetUtcNow();
}
