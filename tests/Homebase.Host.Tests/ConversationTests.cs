using System.Text.Json.Nodes;
using Homebase.Data.Entities;
using Homebase.Host.Assistant;
using Homebase.Host.Identity;
using Homebase.Host.Web;

namespace Homebase.Host.Tests;

/// <summary>How stored messages become the Claude request and the chat pane. No database or Claude involved.</summary>
public sealed class ConversationTests
{
    private static ConversationMessage Msg(int seq, long turn, MessageKind kind, object content) => new()
    {
        Seq = seq,
        TurnId = turn,
        Kind = kind,
        ContentJson = content is JsonNode n ? n.ToJsonString() : Conversations.Serialize(content),
    };

    private static JsonObject ToolUse(string id, string name) => new()
    {
        ["content"] = new JsonArray(
            new JsonObject { ["type"] = "thinking", ["thinking"] = "", ["signature"] = "sig" },
            new JsonObject { ["type"] = "tool_use", ["id"] = id, ["name"] = name, ["input"] = new JsonObject() }),
    };

    private static JsonObject Results(string id) => new()
    {
        ["results"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = "{}" }),
        ["proposals"] = new JsonArray(new JsonObject { ["id"] = "p1", ["summary"] = "Swim" }),
    };

    private static JsonObject Text(string text) => new() { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) };

    private static readonly byte[] Pdf = "%PDF-1.4"u8.ToArray();

    [Fact]
    public async Task Files_go_to_Claude_only_in_their_own_turn_and_are_notes_afterwards()
    {
        var files = new List<AttachedFile> { new(7, "swim.pdf", "pdf", null), new(8, "plan.xlsx", "xlsx", "<sheet name=\"A\">\n1,2\n</sheet>") };
        var messages = new List<ConversationMessage>
        {
            Msg(1, 1, MessageKind.User, new UserContent("Add these", files)),
            Msg(2, 1, MessageKind.Assistant, Text("Proposed.")),
            Msg(3, 2, MessageKind.User, new UserContent("Thanks", [])),
        };
        var turns = new Dictionary<long, TurnStatus> { [1] = TurnStatus.Done, [2] = TurnStatus.Running };
        var reads = new List<long>();
        Task<FileBytes?> Read(long id) { reads.Add(id); return Task.FromResult<FileBytes?>(new FileBytes(Pdf, "application/pdf")); }

        // Turn 1 is running: the PDF goes as a document and the workbook as its text.
        var first = await Conversations.BuildHistoryAsync(messages.Take(1).ToList(), turns, 1, Read);
        var blocks = first[0]["content"]!.AsArray();
        Assert.Equal("document", blocks[0]!["type"]!.GetValue<string>());
        Assert.Contains("source_ref=\"import:8\"", blocks[1]!["text"]!.GetValue<string>());
        Assert.Contains("- import:7 (PDF: swim.pdf)", blocks[2]!["text"]!.GetValue<string>());
        Assert.Equal([7L], reads);

        // Turn 2: turn 1's files are a one-line note each, and nothing is read.
        reads.Clear();
        var later = await Conversations.BuildHistoryAsync(messages, turns, 2, Read);
        Assert.Equal(3, later.Count);
        var note = later[0]["content"]!.GetValue<string>();
        Assert.Contains("[imported earlier: swim.pdf, import:7]", note);
        Assert.Contains("[imported earlier: plan.xlsx, import:8]", note);
        Assert.Empty(reads);
    }

    [Fact]
    public async Task Failed_turns_are_left_out_and_unanswered_tool_calls_dropped()
    {
        var messages = new List<ConversationMessage>
        {
            Msg(1, 1, MessageKind.User, new UserContent("Refused one", [])),
            Msg(2, 2, MessageKind.User, new UserContent("Stopped mid-tool", [])),
            Msg(3, 2, MessageKind.Assistant, ToolUse("t1", "get_context")),
            Msg(4, 2, MessageKind.ToolResults, Results("t1")),
            Msg(5, 2, MessageKind.Assistant, ToolUse("t2", "list_events")),
            Msg(6, 3, MessageKind.User, new UserContent("Never answered", [])),
            Msg(7, 4, MessageKind.Notice, new NoticeContent("[Homebase] Accepted 1 proposal.")),
        };
        var turns = new Dictionary<long, TurnStatus> { [1] = TurnStatus.Failed, [2] = TurnStatus.Stopped, [3] = TurnStatus.Failed, [4] = TurnStatus.Running };
        var history = await Conversations.BuildHistoryAsync(messages, turns, 4, _ => Task.FromResult<FileBytes?>(null));

        Assert.Equal(["user", "assistant", "user", "user", "user"], history.Select(m => m["role"]!.GetValue<string>()));
        Assert.Equal("Stopped mid-tool", history[0]["content"]!.GetValue<string>());
        Assert.Equal("tool_result", history[2]["content"]![0]!["type"]!.GetValue<string>());
        // The stopped turn ends with a note, so Claude doesn't carry on with it.
        Assert.Equal(Conversations.StoppedNote, history[3]["content"]!.GetValue<string>());
        Assert.Equal("[Homebase] Accepted 1 proposal.", history[4]["content"]!.GetValue<string>());
        // Thinking blocks are kept exactly as returned.
        Assert.Equal("sig", history[1]["content"]![0]!["signature"]!.GetValue<string>());
    }

    [Fact]
    public void The_pane_shows_messages_tools_proposals_and_errors()
    {
        var messages = new List<ConversationMessage>
        {
            Msg(1, 1, MessageKind.User, new UserContent("Add swim", [new AttachedFile(7, "swim.pdf", "pdf", null)])),
            Msg(2, 1, MessageKind.Assistant, ToolUse("t1", "propose_events")),
            Msg(3, 1, MessageKind.ToolResults, Results("t1")),
            Msg(4, 1, MessageKind.Assistant, Text("Proposed swim.")),
            Msg(5, 2, MessageKind.User, new UserContent("Again", [])),
        };
        var turns = new List<AssistantTurn>
        {
            new() { TurnId = 1, Status = TurnStatus.Done },
            new() { TurnId = 2, Status = TurnStatus.Failed, Error = "Claude declined to answer that." },
        };
        var items = Conversations.PaneItems(messages, turns);
        Assert.Equal(["user", "tool", "proposals", "assistant", "user", "error"], items.Select(i => i["kind"]!.GetValue<string>()));
        Assert.Equal("swim.pdf", items[0]["files"]![0]!.GetValue<string>());
        Assert.False(items[1]["isError"]!.GetValue<bool>());
        Assert.Equal("p1", items[2]["items"]![0]!["id"]!.GetValue<string>());
        Assert.Equal("Claude declined to answer that.", items[5]["text"]!.GetValue<string>());
    }

    [Fact]
    public void Accepted_notes_show_ahead_of_the_message_they_were_saved_with()
    {
        var messages = new List<ConversationMessage>
        {
            Msg(1, 1, MessageKind.User, new UserContent("Dentist Thursday 4", [])),
            Msg(2, 1, MessageKind.Assistant, Text("")),
            Msg(3, 2, MessageKind.User, new UserContent("Remind me the evening before", [], ReviewNote: "[Homebase] Proposal review: 1 of 1 accepted.",
                Accepted: [new AcceptedNote("Dentist, Thu 3 Dec 4pm", "create_event")])),
        };
        var items = Conversations.PaneItems(messages, [new() { TurnId = 1, Status = TurnStatus.Done }, new() { TurnId = 2, Status = TurnStatus.Done }]);
        var kinds = items.Select(i => i["kind"]!.GetValue<string>()).ToList();
        Assert.Equal(kinds.IndexOf("user", 1) - 1, kinds.IndexOf("accepted"));
        Assert.Equal("Dentist, Thu 3 Dec 4pm", items[kinds.IndexOf("accepted")]["summary"]!.GetValue<string>());
    }

    [Fact]
    public void A_user_may_follow_only_their_own_turn_channel()
    {
        var me = new ScopedCurrentUser();
        me.Set(5, 9);
        Assert.True(WebApi.MaySubscribe(me, "/users/5/turns"));
        Assert.True(WebApi.MaySubscribe(me, "/households/9"));
        Assert.False(WebApi.MaySubscribe(me, "/users/6/turns"));
        Assert.False(WebApi.MaySubscribe(me, "/households/10"));
    }

    [Fact]
    public void Haiku_costs_follow_list_prices_including_the_long_prompt_rate()
    {
        Assert.Equal(0.00015m, Pricing.Cost("claude-haiku-5-5", new TokenUsage(1000, 100, 0, 0)));
        // Over 100K prompt tokens, Haiku 5.5 charges five times as much.
        Assert.Equal(5 * (150_000 * 0.1m / 1_000_000), Pricing.Cost("claude-haiku-5-5", new TokenUsage(150_000, 0, 0, 0)));
    }

    [Fact]
    public async Task A_date_note_goes_ahead_of_the_message_in_every_request_but_not_in_the_pane()
    {
        var note = Conversations.DateChangedNote(new DateTime(2026, 11, 22, 21, 0, 0), new DateTime(2026, 11, 23, 8, 15, 0), "America/New_York");
        Assert.Contains("Sunday 2026-11-22", note);
        Assert.Contains("Monday 2026-11-23, 08:15", note);
        var messages = new List<ConversationMessage>
        {
            Msg(1, 1, MessageKind.User, new UserContent("Tomorrow?", [], note)),
            Msg(2, 1, MessageKind.Assistant, Text("Tuesday.")),
            Msg(3, 2, MessageKind.User, new UserContent("Thanks", [new(8, "a.txt", "text", "x")], note)),
        };
        var turns = new Dictionary<long, TurnStatus> { [1] = TurnStatus.Done, [2] = TurnStatus.Running };
        var history = await Conversations.BuildHistoryAsync(messages, turns, 2, _ => Task.FromResult<FileBytes?>(null));

        Assert.Equal($"{note}\n\nTomorrow?", history[0]["content"]!.GetValue<string>());
        Assert.Equal(note, history[2]["content"]!.AsArray()[0]!["text"]!.GetValue<string>());
        // Old stored messages, without the field, still read.
        var old = new ConversationMessage { Seq = 1, TurnId = 3, Kind = MessageKind.User, ContentJson = """{"text":"Hi","files":[]}""" };
        var plain = await Conversations.BuildHistoryAsync([old], new Dictionary<long, TurnStatus> { [3] = TurnStatus.Running }, 3, _ => Task.FromResult<FileBytes?>(null));
        Assert.Equal("Hi", plain[0]["content"]!.GetValue<string>());
    }
}

/// <summary>The "who is writing" note added after the fixed system prompt.</summary>
public sealed class WhoIsWritingTests
{
    [Fact]
    public void A_linked_account_tells_the_assistant_who_I_am()
    {
        var note = SystemPrompt.WhoIsWriting("Steve Matinelli", owner: true, new Homebase.Core.Member { Id = "steve", Name = "Steve", Role = Homebase.Core.Role.Adult });
        Assert.Contains("The person writing is Steve (member id \"steve\", adult), the household's owner.", note);
        Assert.Contains("\"I\", \"me\" and \"my\" mean Steve", note);
    }

    [Fact]
    public void An_unlinked_account_asks_only_when_it_matters()
    {
        var note = SystemPrompt.WhoIsWriting("Sam Smith", owner: false, null);
        Assert.Contains("The person writing is Sam Smith, an adult in the household.", note);
        Assert.Contains("This is me", note);
    }
}
