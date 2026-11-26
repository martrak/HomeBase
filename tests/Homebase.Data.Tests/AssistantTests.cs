using System.Text.Json;
using System.Text.Json.Nodes;
using Homebase.Core;
using Homebase.Data.Entities;
using Homebase.Host.Assistant;
using Homebase.Host.Realtime;
using Homebase.Host.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Homebase.Data.Tests.PostgresFixture;

namespace Homebase.Data.Tests;

/// <summary>The assistant's turn loop on the server, against a fake Claude and the real database, tools and queue.</summary>
[Collection(PostgresCollection.Name)]
public sealed class AssistantTests : IDisposable
{
    private readonly PostgresFixture _pg;

    public AssistantTests(PostgresFixture pg)
    {
        _pg = pg;
        pg.Claude.Reset();
        pg.Clock.Now = null;
    }

    public void Dispose()
    {
        _pg.Claude.Reset();
        _pg.Clock.Now = null;
    }

    private static AssistantService Assistant(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<AssistantService>();

    /// <summary>Sends a message as the user would; returns the queued turn's ID.</summary>
    private async Task<long> SendAsync(long user, long home, string text = "Hello", bool notice = false)
    {
        await using var scope = _pg.As(user, home);
        var started = await Assistant(scope).StartAsync(new TurnRequest(text, null, notice), default);
        return JsonSerializer.SerializeToNode(started)!["turnId"]!.GetValue<long>();
    }

    /// <summary>Takes the turn off the queue and runs it, as the worker would, collecting what was published.</summary>
    private async Task<(AssistantTurn Turn, List<RealtimeMessage> Events)> RunAsync(long user, long home, long turnId)
    {
        var queue = _pg.Services.GetRequiredService<ChannelTurnQueue>();
        TurnJob? job = null;
        while (queue.Reader.TryRead(out var next)) if (next.TurnId == turnId) job = next;
        Assert.NotNull(job);

        var hub = _pg.Services.GetRequiredService<LocalRealtimeHub>();
        var channel = TurnEvents.Channel(user);
        var events = hub.Subscribe(channel);
        try
        {
            await using (var scope = _pg.As(user, home))
                await scope.ServiceProvider.GetRequiredService<AssistantTurnProcessor>().RunAsync(job, default);
            var list = new List<RealtimeMessage>();
            while (events.Reader.TryRead(out var e)) list.Add(e);
            await using var check = _pg.As(user, home);
            return (await Db(check).AssistantTurns.SingleAsync(t => t.TurnId == turnId), list);
        }
        finally
        {
            hub.Unsubscribe(channel, events);
        }
    }

    private async Task<JsonNode> CurrentAsync(long user, long home)
    {
        await using var scope = _pg.As(user, home);
        return JsonSerializer.SerializeToNode(await Assistant(scope).CurrentAsync(default), Json.Web)!;
    }

    [Fact]
    public async Task Tools_run_in_process_and_the_turn_can_be_reloaded()
    {
        var (user, home) = await _pg.NewHouseholdAsync();
        _pg.Claude.Reply = n => n == 0
            ? FakeClaude.Tools(("get_context", new JsonObject()), ("propose_note", new JsonObject { ["text"] = "Soccer is at the north field." }))
            : FakeClaude.Text("I proposed the note.");

        var turnId = await SendAsync(user, home, "Remember soccer is at the north field");
        var (turn, events) = await RunAsync(user, home, turnId);

        Assert.Equal(TurnStatus.Done, turn.Status);
        Assert.Null(turn.Error);
        Assert.True(turn.CostUsd > 0);
        Assert.Equal(2, _pg.Claude.Requests.Count);
        // The second request carries the first reply (thinking included) and both tool results in one message.
        var second = _pg.Claude.Requests[1].Messages;
        Assert.Equal(3, second.Count);
        Assert.Equal(new[] { "turn", "tool", "tool", "tool", "tool", "proposals", "text", "done" }, events.Select(e => e.Type));
        Assert.Equal("I proposed the note.", events.Single(e => e.Type == "text").Data["delta"]!.GetValue<string>());
        Assert.Equal("done", events[^1].Data["status"]!.GetValue<string>());

        // The tool ran as this user, in this household: the proposal is there for review.
        await using (var scope = _pg.As(user, home))
        {
            var calendar = Calendar(scope);
            calendar.Open(write: false);
            Assert.Contains(calendar.Store.Proposals, p => p.Status == "pending" && p.Note == "Soccer is at the north field.");
            var usage = await Db(scope).HouseholdUsage.SingleAsync();
            Assert.Equal(1, usage.Turns);
            Assert.Equal(200, usage.InputTokens);
        }

        // A page that disconnected mid-turn loads the same conversation back.
        var current = await CurrentAsync(user, home);
        Assert.Null(current["runningTurnId"]);
        Assert.Equal(new[] { "user", "tool", "tool", "proposals", "assistant" }, current["items"]!.AsArray().Select(i => i!["kind"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Replying_instead_of_accepting_rejects_the_chats_waiting_proposals()
    {
        var (user, home) = await _pg.NewHouseholdAsync();
        _pg.Claude.Reply = n => n == 0 ? FakeClaude.Tools(("propose_note", new JsonObject { ["text"] = "Soccer is at the north field." })) : FakeClaude.Text("Proposed.");
        await RunAsync(user, home, await SendAsync(user, home, "Remember soccer is at the north field"));

        // An app note (a review result) isn't a reply: the proposal still waits.
        _pg.Claude.Reset();
        _pg.Claude.Reply = _ => FakeClaude.Text("Noted.");
        await RunAsync(user, home, await SendAsync(user, home, "[Homebase] Something", notice: true));
        static string LastUserText(Anthropic.Models.Messages.MessageCreateParams r) => r.Messages[^1].ToString();
        Assert.DoesNotContain("replied instead of accepting", LastUserText(_pg.Claude.Requests[^1]));
        await using (var scope = _pg.As(user, home))
        {
            var calendar = Calendar(scope);
            calendar.Open(write: false);
            Assert.Equal("pending", Assert.Single(calendar.Store.Proposals).Status);
        }

        // Writing back does: it's rejected, and Claude is told which, ahead of the message.
        _pg.Claude.Reset();
        await RunAsync(user, home, await SendAsync(user, home, "Actually it's the south field"));
        var sent = LastUserText(_pg.Claude.Requests[^1]);
        Assert.Contains("replied instead of accepting, so these waiting proposals were rejected", sent);
        Assert.Contains("Note: Soccer is at the north field.", sent);
        Assert.True(sent.IndexOf("replied instead", StringComparison.Ordinal) < sent.IndexOf("south field", StringComparison.Ordinal));
        await using (var scope = _pg.As(user, home))
        {
            var calendar = Calendar(scope);
            calendar.Open(write: false);
            Assert.Equal("rejected", Assert.Single(calendar.Store.Proposals).Status);
        }
        // The chat pane doesn't show the note.
        var items = (await CurrentAsync(user, home))["items"]!.AsArray();
        Assert.DoesNotContain(items, i => i!["text"]?.GetValue<string>()?.Contains("replied instead") == true);

        // Nothing left waiting: the next message carries no note.
        _pg.Claude.Reset();
        await RunAsync(user, home, await SendAsync(user, home, "Thanks"));
        Assert.DoesNotContain("replied instead", LastUserText(_pg.Claude.Requests[^1]));
    }

    [Fact]
    public async Task The_hourly_limit_counts_what_the_person_sent_not_app_notes()
    {
        var (user, home) = await _pg.NewHouseholdAsync();
        await RunAsync(user, home, await SendAsync(user, home, "Hello"));
        // Fill the hour: 99 earlier review notes, then 99 more typed messages (with the first, 100).
        async Task FillAsync(MessageKind kind)
        {
            await using var scope = _pg.As(user, home);
            var db = Db(scope);
            var conversation = await db.Conversations.SingleAsync();
            var seq = await db.ConversationMessages.MaxAsync(m => m.Seq);
            for (var i = 0; i < 99; i++)
            {
                var turn = new AssistantTurn { UserId = user, ConversationId = conversation.ConversationId, Status = TurnStatus.Done };
                db.AssistantTurns.Add(turn);
                await db.SaveChangesAsync();
                db.ConversationMessages.Add(new ConversationMessage
                {
                    ConversationId = conversation.ConversationId, Seq = ++seq, TurnId = turn.TurnId, Kind = kind,
                    ContentJson = kind == MessageKind.Notice ? Conversations.Serialize(new NoticeContent("[Homebase] x")) : Conversations.Serialize(new UserContent("x", [])),
                });
            }
            await db.SaveChangesAsync();
        }

        await FillAsync(MessageKind.Notice);
        await RunAsync(user, home, await SendAsync(user, home, "Still fine")); // notes don't count
        await FillAsync(MessageKind.User);
        var limited = await Assert.ThrowsAsync<ApiException>(() => SendAsync(user, home, "One too many"));
        Assert.Equal(429, limited.Status);
    }

    [Fact]
    public async Task A_refusal_fails_the_turn_and_is_left_out_of_the_next_one()
    {
        var (user, home) = await _pg.NewHouseholdAsync();
        _pg.Claude.Reply = n => n == 0 ? FakeClaude.Refusal() : FakeClaude.Text("Sure.");

        var (refused, events) = await RunAsync(user, home, await SendAsync(user, home, "Something refused"));
        Assert.Equal(TurnStatus.Failed, refused.Status);
        Assert.Equal("Claude declined to answer that.", refused.Error);
        Assert.Equal("failed", events[^1].Data["status"]!.GetValue<string>());

        var (next, _) = await RunAsync(user, home, await SendAsync(user, home, "Something else"));
        Assert.Equal(TurnStatus.Done, next.Status);
        Assert.Single(_pg.Claude.Requests[1].Messages);
    }

    [Fact]
    public async Task Stop_ends_the_turn_and_keeps_what_completed()
    {
        var (user, home) = await _pg.NewHouseholdAsync();
        long turnId = 0;
        _pg.Claude.Reply = _ => FakeClaude.Tools(("get_context", new JsonObject()));
        _pg.Claude.Before = async n =>
        {
            await using var scope = _pg.As(user, home);
            await Assistant(scope).CancelAsync(turnId, default);
        };
        turnId = await SendAsync(user, home);
        var (turn, _) = await RunAsync(user, home, turnId);

        Assert.Equal(TurnStatus.Stopped, turn.Status);
        Assert.Equal("Stopped.", turn.Error);
        Assert.Single(_pg.Claude.Requests);
        await using var scope = _pg.As(user, home);
        // The round that finished is saved whole (the call and its result), so the history stays valid.
        Assert.Equal(new[] { MessageKind.User, MessageKind.Assistant, MessageKind.ToolResults },
            await Db(scope).ConversationMessages.Where(m => m.TurnId == turnId).OrderBy(m => m.Seq).Select(m => m.Kind).ToListAsync());
    }

    [Fact]
    public async Task A_turn_stopped_before_it_starts_never_calls_Claude()
    {
        var (user, home) = await _pg.NewHouseholdAsync();
        var turnId = await SendAsync(user, home);
        await using (var scope = _pg.As(user, home)) await Assistant(scope).CancelAsync(turnId, default);
        var (turn, _) = await RunAsync(user, home, turnId);
        Assert.Equal(TurnStatus.Stopped, turn.Status);
        Assert.Empty(_pg.Claude.Requests);
    }

    [Fact]
    public async Task The_round_cap_stops_a_loop_that_never_ends()
    {
        var (user, home) = await _pg.NewHouseholdAsync();
        _pg.Claude.Reply = _ => FakeClaude.Tools(("get_context", new JsonObject()));
        var (turn, _) = await RunAsync(user, home, await SendAsync(user, home));
        Assert.Equal(TurnStatus.Stopped, turn.Status);
        Assert.Equal("Stopped after 25 tool rounds.", turn.Error);
        Assert.Equal(25, _pg.Claude.Requests.Count);
    }

    [Fact]
    public async Task One_turn_at_a_time_and_a_limit_per_hour()
    {
        var (user, home) = await _pg.NewHouseholdAsync();
        await SendAsync(user, home);
        var busy = await Assert.ThrowsAsync<ApiException>(() => SendAsync(user, home));
        Assert.Equal(409, busy.Status);

        var (other, otherHome) = await _pg.NewHouseholdAsync();
        await using (var scope = _pg.As(other, otherHome))
        {
            var db = Db(scope);
            var conversation = new Conversation { UserId = other, LastActivityUtc = DateTime.UtcNow };
            db.Conversations.Add(conversation);
            await db.SaveChangesAsync();
            for (var i = 0; i < 100; i++) db.AssistantTurns.Add(new AssistantTurn { UserId = other, ConversationId = conversation.ConversationId, Status = TurnStatus.Done });
            await db.SaveChangesAsync();
        }
        var limited = await Assert.ThrowsAsync<ApiException>(() => SendAsync(other, otherHome));
        Assert.Equal(429, limited.Status);
    }

    [Fact]
    public async Task The_ceiling_pauses_the_assistant_until_next_month_unless_the_household_is_raised()
    {
        var (user, home) = await _pg.NewHouseholdAsync();
        _pg.Clock.Now = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        await using (var scope = _pg.As(user, home))
        {
            Db(scope).HouseholdUsage.Add(new HouseholdUsage { Month = new DateOnly(2026, 11, 1), CostUsd = 25m });
            await Db(scope).SaveChangesAsync();
        }
        var paused = await Assert.ThrowsAsync<ApiException>(() => SendAsync(user, home));
        Assert.Equal(403, paused.Status);
        Assert.Equal(AssistantOptions.Paused, paused.Message);

        // The household's own setting overrides the default.
        await using (var scope = _pg.As(user, home))
        {
            await Db(scope).Households.Where(h => h.HouseholdId == home).ExecuteUpdateAsync(s => s.SetProperty(h => h.AssistantCeilingUsd, 100m));
        }
        var allowed = await SendAsync(user, home);
        await using (var scope = _pg.As(user, home)) await Assistant(scope).CancelAsync(allowed, default);
        await RunAsync(user, home, allowed);

        // A new month starts from zero.
        var (fresh, freshHome) = await _pg.NewHouseholdAsync();
        await using (var scope = _pg.As(fresh, freshHome))
        {
            Db(scope).HouseholdUsage.Add(new HouseholdUsage { Month = new DateOnly(2026, 10, 1), CostUsd = 40m });
            await Db(scope).SaveChangesAsync();
        }
        Assert.True(await SendAsync(fresh, freshHome) > 0);
    }

    [Fact]
    public async Task A_turn_that_crosses_the_ceiling_stops_after_its_round()
    {
        var (user, home) = await _pg.NewHouseholdAsync();
        // One round costing far more than $25 (300M input tokens).
        _pg.Claude.Reply = _ => FakeClaude.ToolsCosting(300_000_000, ("get_context", new JsonObject()));
        var (turn, _) = await RunAsync(user, home, await SendAsync(user, home));
        Assert.Equal(TurnStatus.Stopped, turn.Status);
        Assert.Equal(AssistantOptions.Paused, turn.Error);
        Assert.Single(_pg.Claude.Requests);
    }

    [Fact]
    public async Task An_app_note_goes_only_to_a_conversation_under_way()
    {
        var (user, home) = await _pg.NewHouseholdAsync();
        await using (var scope = _pg.As(user, home))
            Assert.Null(await Assistant(scope).StartAsync(new TurnRequest("[Homebase] Accepted 1.", null, Notice: true), default));

        _pg.Claude.Reply = _ => FakeClaude.Text("Noted.");
        await RunAsync(user, home, await SendAsync(user, home));
        var (turn, _) = await RunAsync(user, home, await SendAsync(user, home, "[Homebase] Accepted 1.", notice: true));
        Assert.Equal(TurnStatus.Done, turn.Status);
        var items = (await CurrentAsync(user, home))["items"]!.AsArray().Select(i => i!["kind"]!.GetValue<string>());
        Assert.Equal(new[] { "user", "assistant", "notice", "assistant" }, items);
    }
    [Fact]
    public async Task The_first_message_on_a_new_day_tells_Claude_the_date_changed()
    {
        var (user, home) = await _pg.NewHouseholdAsync();
        _pg.Claude.Reply = _ => FakeClaude.Text("OK.");
        static string LastUserText(Anthropic.Models.Messages.MessageCreateParams r) => r.Messages[^1].ToString();

        await RunAsync(user, home, await SendAsync(user, home, "Hello"));
        await RunAsync(user, home, await SendAsync(user, home, "Same day"));
        Assert.DoesNotContain("date has changed", LastUserText(_pg.Claude.Requests[^1]));

        // Two days on, the conversation still open: the next message carries the note, ahead of the user's words.
        _pg.Clock.Now = DateTimeOffset.UtcNow.AddDays(2);
        await RunAsync(user, home, await SendAsync(user, home, "Anything on tomorrow"));
        var sent = LastUserText(_pg.Claude.Requests[^1]);
        Assert.Contains("[Homebase] The date has changed", sent);
        Assert.True(sent.IndexOf("date has changed", StringComparison.Ordinal) < sent.IndexOf("Anything on tomorrow", StringComparison.Ordinal));

        // The chat pane shows only what the user wrote.
        var items = (await CurrentAsync(user, home))["items"]!.AsArray();
        Assert.DoesNotContain(items, i => i!["text"]?.GetValue<string>()?.Contains("date has changed") == true);
    }
    [Fact]
    public async Task Ending_a_conversation_starts_a_fresh_chat_unless_the_user_keeps_going()
    {
        var (user, home) = await _pg.NewHouseholdAsync();
        _pg.Claude.Reply = _ => FakeClaude.Text("OK.");
        await RunAsync(user, home, await SendAsync(user, home, "Add the dentist"));

        // Claude closes the matter: no extra round to answer the tool, and the turn reports it.
        _pg.Claude.Reset();
        _pg.Claude.Reply = _ => FakeClaude.Tools(("end_conversation", new JsonObject()));
        var (ended, events) = await RunAsync(user, home, await SendAsync(user, home, "Thanks, that's all"));
        Assert.Equal(TurnStatus.Done, ended.Status);
        Assert.Single(_pg.Claude.Requests);
        Assert.True(events.Single(e => e.Type == "done").Data["ended"]!.GetValue<bool>());
        Assert.Equal("end", (await CurrentAsync(user, home))["items"]!.AsArray()[^1]!["kind"]!.GetValue<string>());

        // A note from the app doesn't reopen it.
        await using (var scope = _pg.As(user, home))
            Assert.Null(await Assistant(scope).StartAsync(new TurnRequest("[Homebase] Accepted 1.", null, Notice: true), default));

        // The × keeps it going: the next message carries the whole conversation.
        await using (var scope = _pg.As(user, home)) await Assistant(scope).ContinueAsync(false, default);
        _pg.Claude.Reset();
        _pg.Claude.Reply = _ => FakeClaude.Tools(("end_conversation", new JsonObject()));
        await RunAsync(user, home, await SendAsync(user, home, "Oh, one more thing"));
        Assert.True(_pg.Claude.Requests[0].Messages.Count > 1);

        // Ended again and not kept going: the next message is a fresh chat, with the old one still in the pane.
        _pg.Claude.Reset();
        _pg.Claude.Reply = _ => FakeClaude.Text("Hi.");
        await RunAsync(user, home, await SendAsync(user, home, "New thing"));
        Assert.Single(_pg.Claude.Requests[0].Messages);
        var kinds = (await CurrentAsync(user, home))["items"]!.AsArray().Select(i => i!["kind"]!.GetValue<string>()).ToList();
        Assert.Equal("end", kinds[^3]);
        Assert.Equal(new[] { "user", "assistant" }, kinds[^2..]);
    }
    [Fact]
    public async Task Only_the_user_signing_off_ends_it_never_an_app_note_or_a_waiting_proposal()
    {
        var (user, home) = await _pg.NewHouseholdAsync();
        async Task<string> Last() => (await CurrentAsync(user, home))["items"]!.AsArray()[^1]!["kind"]!.GetValue<string>();

        // Ending right after proposing, in the next round of the same reply: refused, so the card stays in the chat.
        _pg.Claude.Reply = n => n switch
        {
            0 => FakeClaude.Tools(("propose_note", new JsonObject { ["text"] = "Soccer is at the north field." })),
            1 => FakeClaude.Tools(("end_conversation", new JsonObject())),
            _ => FakeClaude.Text(""),
        };
        var (turn, events) = await RunAsync(user, home, await SendAsync(user, home, "Remember soccer is at the north field"));
        Assert.Equal(TurnStatus.Done, turn.Status);
        Assert.Equal(3, _pg.Claude.Requests.Count);
        Assert.Contains("still waiting", _pg.Claude.Requests[^1].Messages[^1].ToString());
        Assert.False(events.Single(e => e.Type == "done").Data["ended"]?.GetValue<bool>() ?? false);
        Assert.NotEqual("end", await Last());

        // The Reject button's note: no goodbye from the user, so it's refused even with nothing left waiting.
        string id;
        await using (var scope = _pg.As(user, home))
        {
            var calendar = Calendar(scope);
            calendar.Open(write: true);
            id = Assert.Single(calendar.Store.Proposals).Id;
            calendar.Proposals.Review([], [id]);
            await calendar.CommitAsync(default);
        }
        _pg.Claude.Reset();
        _pg.Claude.Reply = n => n == 0 ? FakeClaude.Tools(("end_conversation", new JsonObject())) : FakeClaude.Text("What should I change?");
        await RunAsync(user, home, await SendAsync(user, home, "[Homebase] Proposal review: 0 of 1 accepted; rejected: 'Note'.", notice: true));
        Assert.Contains("from the app", _pg.Claude.Requests[^1].Messages[^1].ToString());
        Assert.NotEqual("end", await Last());

        // The user's own goodbye, nothing waiting: it ends.
        _pg.Claude.Reset();
        _pg.Claude.Reply = _ => FakeClaude.Tools(("end_conversation", new JsonObject()));
        await RunAsync(user, home, await SendAsync(user, home, "Never mind, that's all"));
        Assert.Equal("end", await Last());
    }
    [Fact]
    public async Task Fifteen_idle_minutes_end_the_conversation()
    {
        var (user, home) = await _pg.NewHouseholdAsync();
        _pg.Claude.Reply = _ => FakeClaude.Text("OK.");
        await RunAsync(user, home, await SendAsync(user, home, "Add the dentist"));
        Assert.NotEqual("end", (await CurrentAsync(user, home))["items"]!.AsArray()[^1]!["kind"]!.GetValue<string>());

        // Twenty minutes on: the pane shows the divider, and a note from the app doesn't reopen it.
        _pg.Clock.Now = DateTimeOffset.UtcNow.AddMinutes(20);
        Assert.Equal("end", (await CurrentAsync(user, home))["items"]!.AsArray()[^1]!["kind"]!.GetValue<string>());
        await using (var scope = _pg.As(user, home))
            Assert.Null(await Assistant(scope).StartAsync(new TurnRequest("[Homebase] Accepted 1.", null, Notice: true), default));

        // × keeps it going: the idle clock restarts and the next message carries the conversation.
        await using (var scope = _pg.As(user, home)) await Assistant(scope).ContinueAsync(false, default);
        Assert.NotEqual("end", (await CurrentAsync(user, home))["items"]!.AsArray()[^1]!["kind"]!.GetValue<string>());
        _pg.Claude.Reset();
        await RunAsync(user, home, await SendAsync(user, home, "And the vet"));
        Assert.True(_pg.Claude.Requests[0].Messages.Count > 1);

        // Idle again, and a message sent: it starts a fresh chat behind a saved divider.
        _pg.Clock.Now = DateTimeOffset.UtcNow.AddMinutes(40);
        _pg.Claude.Reset();
        await using (var scope = _pg.As(user, home))
        {
            var started = JsonSerializer.SerializeToNode(await Assistant(scope).StartAsync(new TurnRequest("Something new", null), default))!;
            Assert.True(started["ended"]!.GetValue<bool>());
            await RunAsync(user, home, started["turnId"]!.GetValue<long>());
        }
        Assert.Single(_pg.Claude.Requests[0].Messages);
        var kinds = (await CurrentAsync(user, home))["items"]!.AsArray().Select(i => i!["kind"]!.GetValue<string>()).ToList();
        Assert.Equal(new[] { "end", "user", "assistant" }, kinds[^3..]);
    }
    [Fact]
    public async Task Reopening_after_more_messages_needs_confirming_and_deletes_them()
    {
        var (user, home) = await _pg.NewHouseholdAsync();
        _pg.Claude.Reply = _ => FakeClaude.Text("OK.");
        await RunAsync(user, home, await SendAsync(user, home, "Add the dentist"));
        _pg.Claude.Reply = _ => FakeClaude.Tools(("end_conversation", new JsonObject()));
        await RunAsync(user, home, await SendAsync(user, home, "Thanks"));
        _pg.Claude.Reply = _ => FakeClaude.Text("Hi.");
        await RunAsync(user, home, await SendAsync(user, home, "Something new"));

        // Not without confirming: nothing is deleted.
        await using (var scope = _pg.As(user, home))
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiException>(() => Assistant(scope).ContinueAsync(false, default))).Status);
        Assert.Contains("end", (await CurrentAsync(user, home))["items"]!.AsArray().Select(i => i!["kind"]!.GetValue<string>()));

        // Confirmed: the divider and everything after it go, and the next message carries on the earlier conversation.
        await using (var scope = _pg.As(user, home)) await Assistant(scope).ContinueAsync(true, default);
        var kinds = (await CurrentAsync(user, home))["items"]!.AsArray().Select(i => i!["kind"]!.GetValue<string>()).ToList();
        Assert.DoesNotContain("end", kinds);
        Assert.Equal("user", kinds[^2]); // "Thanks", whose turn ended it (its tool is the last item)
        _pg.Claude.Reset();
        _pg.Claude.Reply = _ => FakeClaude.Text("Sure.");
        await RunAsync(user, home, await SendAsync(user, home, "One more thing"));
        Assert.True(_pg.Claude.Requests[0].Messages.Count > 1);
    }
    [Fact]
    public async Task The_user_can_end_a_conversation_by_hand()
    {
        var (user, home) = await _pg.NewHouseholdAsync();
        _pg.Claude.Reply = _ => FakeClaude.Text("OK.");
        await RunAsync(user, home, await SendAsync(user, home, "Add the dentist"));

        await using (var scope = _pg.As(user, home)) { await Assistant(scope).EndAsync(default); await Assistant(scope).EndAsync(default); }
        var kinds = (await CurrentAsync(user, home))["items"]!.AsArray().Select(i => i!["kind"]!.GetValue<string>()).ToList();
        Assert.Equal(1, kinds.Count(k => k == "end")); // twice is still one divider
        Assert.Equal("end", kinds[^1]);

        _pg.Claude.Reset();
        await RunAsync(user, home, await SendAsync(user, home, "Something new"));
        Assert.Single(_pg.Claude.Requests[0].Messages);
    }
}
