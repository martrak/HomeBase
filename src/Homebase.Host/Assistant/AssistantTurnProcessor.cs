using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using Homebase.Core;
using Homebase.Data;
using Homebase.Data.Entities;
using Homebase.Host.Calendar;
using Homebase.Host.Files;
using Homebase.Host.Identity;
using Homebase.Host.Logging;
using Homebase.Host.Realtime;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Host.Assistant;

/// <summary>
/// Runs one assistant turn: the tool loop that used to run in the browser (<c>apiChat.runTurn</c>). Called by the
/// local <see cref="TurnWorker"/> now and by the cloud's turn Lambda later, in a scope acting as the turn's user.
/// <list type="bullet">
/// <item>Each round streams one Claude request; text goes to the user's turn channel as it arrives.</item>
/// <item>Tools run in-process, each call as its own unit of work (it locks the household only while it runs).</item>
/// <item>Every message is saved as it completes, so a page that disconnects can reload the turn.</item>
/// <item>The stop flag is checked between stream events (locally) and between rounds; the household's ceiling
/// before each round after the first.</item>
/// </list>
/// Logs IDs, token counts, cost, tool names and timings; never message text, tool inputs or file contents.
/// </summary>
public sealed class AssistantTurnProcessor(
    HomebaseDbContext db,
    ScopedCurrentUser user,
    IServiceScopeFactory scopes,
    IClaudeClient claude,
    AssistantOptions options,
    IRealtimePublisher realtime,
    IFileStore files,
    TurnCancellations cancellations,
    UsageLedger usage,
    TimeProvider clock,
    ICallSiteLogger<AssistantTurnProcessor> log)
{
    /// <summary>Tool definitions are the same for every household and turn; built once, in a fixed order (the prompt cache depends on it).</summary>
    private static IReadOnlyList<ToolUnion>? _tools;

    public async Task RunAsync(TurnJob job, CancellationToken stopping)
    {
        var turn = await db.AssistantTurns.SingleOrDefaultAsync(t => t.TurnId == job.TurnId, stopping);
        if (turn is null || turn.Status != TurnStatus.Queued) return;
        var conversation = await db.Conversations.SingleAsync(c => c.ConversationId == turn.ConversationId, stopping);

        var cts = cancellations.Register(turn.TurnId, stopping);
        await using var events = new TurnEvents(realtime, job.UserId, turn.TurnId, options.TextBatch);
        var timer = Stopwatch.StartNew();
        var rounds = 0;
        try
        {
            if (turn.CancelRequested) { Finish(turn, TurnStatus.Stopped, "Stopped."); return; }
            if (string.IsNullOrWhiteSpace(options.ApiKey)) { Finish(turn, TurnStatus.Failed, AssistantOptions.NotConfigured); return; }

            turn.Status = TurnStatus.Running;
            await db.SaveChangesAsync(stopping);
            await events.PublishAsync("turn", new { turnId = turn.TurnId, status = "running" });
            log.LogInformation("Turn started: TurnId={TurnId}", [turn.TurnId]);

            var (status, error) = await LoopAsync(turn, conversation, events, cts.Token, () => rounds++);
            Finish(turn, status, error);
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
            Finish(turn, TurnStatus.Stopped, "Stopped.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Turn failed: TurnId={TurnId}", [turn.TurnId]);
            Finish(turn, TurnStatus.Failed, Describe(ex));
        }
        finally
        {
            cancellations.Unregister(turn.TurnId);
            conversation.LastActivityUtc = clock.GetUtcNow().UtcDateTime;
            // Save the outcome even when the host is stopping, so the turn doesn't look like it's still running.
            await db.SaveChangesAsync(CancellationToken.None);
            await events.PublishAsync("done", new
            {
                turnId = turn.TurnId,
                status = turn.Status.ToString().ToLowerInvariant(),
                error = turn.Error,
                cost = turn.CostUsd,
                conversationCost = conversation.CostUsd,
                ended = Ended,
            });
            log.LogInformation("Turn finished: TurnId={TurnId} Status={Status} Rounds={Rounds} CostUsd={CostUsd} Ms={Ms}",
                [turn.TurnId, turn.Status, rounds, turn.CostUsd, timer.ElapsedMilliseconds]);
        }
    }

    /// <summary>Whether the turn ended the conversation (end_conversation), for the done event.</summary>
    private bool Ended { get; set; }

    private void Finish(AssistantTurn turn, TurnStatus status, string? error)
    {
        turn.Status = status;
        turn.Error = error;
        turn.FinishedAtUtc = clock.GetUtcNow().UtcDateTime;
    }

    private async Task<(TurnStatus, string?)> LoopAsync(AssistantTurn turn, Conversation conversation, TurnEvents events, CancellationToken ct, Action countRound)
    {
        var stored = await db.ConversationMessages.Where(m => m.ConversationId == conversation.ConversationId).OrderBy(m => m.Seq).ToListAsync(ct);
        await NoteDateChangeAsync(turn, stored, ct);
        await RejectRepliedToAsync(turn, stored, ct);
        var statuses = await db.AssistantTurns.Where(t => t.ConversationId == conversation.ConversationId).ToDictionaryAsync(t => t.TurnId, t => t.Status, ct);
        var history = await Conversations.BuildHistoryAsync(stored, statuses, turn.TurnId, ReadFileAsync);
        var seq = stored.Count == 0 ? 0 : stored.Max(m => m.Seq);
        var tools = await ToolsAsync();
        var system = $"{SystemPrompt.Text}\n{await WhoIsWritingAsync(ct)}";
        var jsonRetries = 0;
        var ended = false;
        var madeThisTurn = new List<string>();
        var auto = Conversations.IsAuto(stored.FirstOrDefault(m => m.TurnId == turn.TurnId && m.Kind is MessageKind.User or MessageKind.Notice));

        for (var round = 0; round < options.MaxRounds; round++)
        {
            if (await StopRequestedAsync(turn, ct)) return (TurnStatus.Stopped, "Stopped.");
            if (round > 0 && await usage.OverCeilingAsync(turn.HouseholdId, ct)) return (TurnStatus.Stopped, AssistantOptions.Paused);
            countRound();

            Message reply;
            try
            {
                reply = await claude.StreamAsync(Request(system, history, tools), events.Text, ct);
                jsonRetries = 0;
            }
            catch (JsonException) when (!ct.IsCancellationRequested && jsonRetries++ < 2)
            {
                // A streamed tool input that isn't valid JSON: nothing was saved, so ask again.
                log.LogWarning("Tool input wasn't valid JSON; retrying the round: TurnId={TurnId}", [turn.TurnId]);
                continue;
            }

            var u = reply.Usage;
            var cost = await usage.RecordAsync(turn.HouseholdId, reply.Model, new TokenUsage(u.InputTokens, u.OutputTokens, u.CacheCreationInputTokens ?? 0, u.CacheReadInputTokens ?? 0), round == 0, CancellationToken.None);
            turn.CostUsd += cost;
            conversation.CostUsd += cost;

            if (reply.StopReason == "refusal") return (TurnStatus.Failed, "Claude declined to answer that.");
            var content = Conversations.AssistantContent(reply);
            var uses = content.Where(b => b!["type"]!.GetValue<string>() == "tool_use").Select(b => b!.AsObject()).ToList();
            if (reply.StopReason == "max_tokens" && uses.Count > 0) return (TurnStatus.Failed, "The reply was cut off mid tool call.");

            history.Add(new JsonObject { ["role"] = "assistant", ["content"] = content.DeepClone() });
            Save(turn, ++seq, MessageKind.Assistant, new JsonObject { ["content"] = content });
            await db.SaveChangesAsync(CancellationToken.None);

            if (reply.StopReason == "pause_turn") continue;
            if (uses.Count == 0)
            {
                // end_conversation came with other tools, so Claude had one more round: the divider follows it.
                if (ended) { Save(turn, ++seq, MessageKind.End, new JsonObject()); await db.SaveChangesAsync(CancellationToken.None); Ended = true; }
                return (TurnStatus.Done, null);
            }

            // Run every tool the reply asked for, then answer them all in one user message.
            var results = new JsonArray();
            var proposals = new JsonArray();
            // end_conversation runs last, so it sees what the reply's other tools proposed.
            foreach (var use in uses.OrderBy(u => u["name"]!.GetValue<string>() == Conversations.EndTool))
            {
                var id = use["id"]!.GetValue<string>();
                var name = use["name"]!.GetValue<string>();
                var input = use["input"]?.ToJsonString() ?? "{}";
                await events.PublishAsync("tool", new { turnId = turn.TurnId, id, name, input, state = "start" });
                var started = Stopwatch.GetTimestamp();
                var (text, isError, ui) = name == Conversations.EndTool
                    ? EndTool(await EndRefusalAsync(turn, stored, madeThisTurn))
                    : await CallToolAsync(name, use["input"], auto);
                if (name == Conversations.EndTool && !isError) ended = true;
                log.LogInformation("Tool call: TurnId={TurnId} Tool={Tool} IsError={IsError} Ms={Ms}", [turn.TurnId, name, isError, Stopwatch.GetElapsedTime(started).TotalMilliseconds]);
                await events.PublishAsync("tool", new { turnId = turn.TurnId, id, name, input, state = "done", isError });
                if (ui is not null) await events.PublishAsync("ui", new { turnId = turn.TurnId, command = ui });
                if (!isError && name.StartsWith("propose_", StringComparison.Ordinal))
                {
                    var made = Conversations.ProposalsIn(text);
                    if (made.Count > 0)
                    {
                        await events.PublishAsync("proposals", new { turnId = turn.TurnId, items = made.DeepClone() });
                        foreach (var p in made) proposals.Add(p!.DeepClone());
                        madeThisTurn.AddRange(made.Select(p => p?["id"]?.GetValue<string>()).OfType<string>());
                    }
                }
                var result = new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = text };
                if (isError) result["is_error"] = true;
                results.Add(result);
            }
            history.Add(new JsonObject { ["role"] = "user", ["content"] = results.DeepClone() });
            Save(turn, ++seq, MessageKind.ToolResults, new JsonObject { ["results"] = results, ["proposals"] = proposals });
            // Ending is the last thing Claude does: no round to answer the tool result. The divider follows the turn.
            if (ended && uses.All(u => u["name"]!.GetValue<string>() == Conversations.EndTool))
            {
                Save(turn, ++seq, MessageKind.End, new JsonObject());
                await db.SaveChangesAsync(CancellationToken.None);
                Ended = true;
                return (TurnStatus.Done, null);
            }
            await db.SaveChangesAsync(CancellationToken.None);
        }
        return (TurnStatus.Stopped, $"Stopped after {options.MaxRounds} tool rounds.");
    }

    private static (string, bool, JsonObject?) EndTool(string? refusal) => refusal is null
        ? ("Ended. The chat shows a divider; the user's next message starts a fresh conversation.", false, null)
        : (refusal, true, null);

    /// <summary>
    /// Why end_conversation can't end this conversation, or null when it can. Only the user signing off ends it: not a
    /// note from the app (a Reject from the card is a question to ask, not a goodbye), and not while a proposal from
    /// this chat, earlier or in this reply, still waits for review.
    /// </summary>
    private async Task<string?> EndRefusalAsync(AssistantTurn turn, List<ConversationMessage> stored, List<string> madeThisTurn)
    {
        if (stored.FirstOrDefault(m => m.TurnId == turn.TurnId) is not { Kind: MessageKind.User })
            return "Not ended: this message is from the app, not the user signing off. Answer it (after a Reject, ask briefly what to change) and wait for the user.";
        var ids = Conversations.CurrentChatProposals(stored, turn.TurnId)
            .Concat(madeThisTurn).Distinct().ToList();
        if (ids.Count == 0) return null;
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ScopedCurrentUser>().Set(user.UserId, user.HouseholdId);
        var calendar = scope.ServiceProvider.GetRequiredService<CalendarContext>();
        calendar.Open(write: false);
        var waiting = ids.Where(id => calendar.Proposals.Store.GetProposal(id)?.Status == ProposalStatus.Pending).ToList();
        return waiting.Count == 0 ? null
            : $"Not ended: {waiting.Count} proposal(s) from this chat are still waiting for the user to review. Stop here and wait for them.";
    }

    private void Save(AssistantTurn turn, int seq, MessageKind kind, JsonObject content) =>
        db.ConversationMessages.Add(new ConversationMessage
        {
            ConversationId = turn.ConversationId,
            Seq = seq,
            TurnId = turn.TurnId,
            Kind = kind,
            ContentJson = content.ToJsonString(),
        });

    /// <summary>The turn's user and, when their account is linked to one, their calendar member.</summary>
    /// <summary>
    /// When the household's local date differs from the date of this conversation's previous turn, saves a note on the
    /// turn's message (see <see cref="Conversations.DateChangedNote"/>). Once per turn: a message already noted keeps its note.
    /// </summary>
    private async Task NoteDateChangeAsync(AssistantTurn turn, List<ConversationMessage> stored, CancellationToken ct)
    {
        var message = stored.FirstOrDefault(m => m.TurnId == turn.TurnId && m.Kind is MessageKind.User or MessageKind.Notice);
        if (message is null) return;
        var previousUtc = await db.AssistantTurns.AsNoTracking()
            .Where(t => t.ConversationId == turn.ConversationId && t.TurnId < turn.TurnId)
            .OrderByDescending(t => t.TurnId).Select(t => (DateTime?)t.CreatedAtUtc).FirstOrDefaultAsync(ct);
        if (previousUtc is null) return;

        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ScopedCurrentUser>().Set(user.UserId, user.HouseholdId);
        var store = scope.ServiceProvider.GetRequiredService<CalendarContext>().Open(write: false);
        var zone = store.Time.Zone;
        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(clock.GetUtcNow().UtcDateTime, zone);
        var previousLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(previousUtc.Value, DateTimeKind.Utc), zone);
        if (previousLocal.Date == nowLocal.Date) return;

        var note = Conversations.DateChangedNote(previousLocal, nowLocal, store.Settings.TimeZone);
        if (message.Kind == MessageKind.User)
        {
            var content = JsonSerializer.Deserialize<UserContent>(message.ContentJson, Json.Web)!;
            if (content.DateNote is not null) return;
            message.ContentJson = Conversations.Serialize(content with { DateNote = note });
        }
        else
        {
            var content = JsonSerializer.Deserialize<NoticeContent>(message.ContentJson, Json.Web)!;
            if (content.DateNote is not null) return;
            message.ContentJson = Conversations.Serialize(content with { DateNote = note });
        }
        await db.SaveChangesAsync(ct);
        log.LogInformation("Date changed since the last turn; noted: TurnId={TurnId}", [turn.TurnId]);
    }

    /// <summary>
    /// The user wrote back instead of accepting: the proposals this chat still has waiting are rejected, and the note
    /// on the message tells Claude which (see <see cref="Conversations.RejectedByReplyNote"/>). App notes (a review
    /// result) don't count as a reply. Once per turn: a message already noted keeps its note.
    /// </summary>
    private async Task RejectRepliedToAsync(AssistantTurn turn, List<ConversationMessage> stored, CancellationToken ct)
    {
        var message = stored.FirstOrDefault(m => m.TurnId == turn.TurnId && m.Kind == MessageKind.User);
        if (message is null) return;
        var content = JsonSerializer.Deserialize<UserContent>(message.ContentJson, Json.Web)!;
        if (content.RejectedNote is not null) return;
        var ids = Conversations.CurrentChatProposals(stored, turn.TurnId);
        if (ids.Count == 0) return;

        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ScopedCurrentUser>().Set(user.UserId, user.HouseholdId);
        var calendar = scope.ServiceProvider.GetRequiredService<CalendarContext>();
        calendar.Open(write: true);
        var waiting = ids.Where(id => calendar.Proposals.Store.GetProposal(id)?.Status == ProposalStatus.Pending).ToList();
        if (waiting.Count == 0) return;
        var outcome = calendar.Proposals.Review([], waiting);
        await calendar.CommitAsync(CancellationToken.None);
        if (outcome.Rejected.Count == 0) return;

        message.ContentJson = Conversations.Serialize(content with { RejectedNote = Conversations.RejectedByReplyNote(outcome.Rejected.Select(p => p.Summary)) });
        await db.SaveChangesAsync(ct);
        log.LogInformation("Replied to instead of accepted; rejected: TurnId={TurnId} Rejected={Rejected}", [turn.TurnId, outcome.Rejected.Count]);
    }

    private async Task<string> WhoIsWritingAsync(CancellationToken ct)
    {
        var name = await db.Users.AsNoTracking().Where(u => u.UserId == user.UserId).Select(u => u.DisplayName).SingleOrDefaultAsync(ct) ?? "Family member";
        var me = await db.HouseholdMemberships.AsNoTracking()
            .Where(m => m.UserId == user.UserId && m.HouseholdId == user.HouseholdId)
            .Select(m => new { m.Role, m.MemberId })
            .SingleOrDefaultAsync(ct);
        Member? member = null;
        if (me?.MemberId is not null)
        {
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ScopedCurrentUser>().Set(user.UserId, user.HouseholdId);
            var calendar = scope.ServiceProvider.GetRequiredService<CalendarContext>();
            member = calendar.Open(write: false).Members.FirstOrDefault(m => m.Id == me.MemberId);
        }
        return SystemPrompt.WhoIsWriting(name, me?.Role == HouseholdRole.Owner, member);
    }

    private MessageCreateParams Request(string system, List<JsonObject> history, IReadOnlyList<ToolUnion> tools) => new()
    {
        Model = options.Model,
        MaxTokens = options.MaxTokens,
        System = system,
        Thinking = new ThinkingConfigAdaptive(),
        OutputConfig = new OutputConfig { Effort = Effort.Medium },
        CacheControl = new CacheControlEphemeral(),
        Tools = tools,
        Messages = history.Select(Conversations.ToParam).ToList(),
    };

    /// <summary>The stop button: the row's flag (what the cloud worker sees) or, mid-stream, the local token.</summary>
    private async Task<bool> StopRequestedAsync(AssistantTurn turn, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await db.AssistantTurns.Where(t => t.TurnId == turn.TurnId).Select(t => t.CancelRequested).SingleAsync(ct);
    }

    private async Task<IReadOnlyList<ToolUnion>> ToolsAsync()
    {
        if (_tools is not null) return _tools;
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ScopedCurrentUser>().Set(user.UserId, user.HouseholdId);
        var calendar = scope.ServiceProvider.GetRequiredService<CalendarContext>();
        calendar.Open(write: false);
        // Streamed tool inputs arrive as they're generated; the input is checked before a tool runs.
        return _tools = calendar.Tools.All
            .Select(t => (ToolUnion)Tool.FromRawUnchecked(Conversations.ToRaw(new JsonObject
            {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["input_schema"] = t.InputSchema.DeepClone(),
                ["eager_input_streaming"] = true,
            })))
            .Append(Tool.FromRawUnchecked(Conversations.ToRaw(new JsonObject
            {
                ["name"] = Conversations.EndTool,
                ["description"] = Conversations.EndToolDescription,
                ["input_schema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            })))
            .ToList();
    }

    /// <summary>Runs one tool as its own unit of work, acting as the turn's user (changes record <c>Actor</c> = Assistant).
    /// Display commands come back to this turn only.</summary>
    private async Task<(string Text, bool IsError, JsonObject? Ui)> CallToolAsync(string name, JsonNode? input, bool auto)
    {
        if (input is not JsonObject args) return ("Tool input must be a JSON object.", true, null);
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ScopedCurrentUser>().Set(user.UserId, user.HouseholdId);
        var calendar = scope.ServiceProvider.GetRequiredService<CalendarContext>();
        if (!calendar.Runner.Has(name)) return ($"Unknown tool '{name}'.", true, null);
        calendar.Open(write: true);
        calendar.Proposals.AutoApply = auto;
        JsonObject? ui = null;
        void Capture(string type, JsonObject payload) => ui = new JsonObject { ["type"] = type, ["payload"] = payload };
        calendar.Tools.UiCommand += Capture;
        try
        {
            var (text, isError) = calendar.Runner.Call(name, (JsonObject)args.DeepClone());
            // Not cancellable: once a tool has run, its change is committed even if the user pressed stop.
            await calendar.CommitAsync(CancellationToken.None);
            return (text, isError, ui);
        }
        finally
        {
            calendar.Tools.UiCommand -= Capture;
        }
    }

    private async Task<FileBytes?> ReadFileAsync(long importId)
    {
        var import = await db.Imports.SingleOrDefaultAsync(i => i.ImportId == importId);
        if (import is null || import.Status == ImportStatus.Deleted) return null;
        var bytes = await files.ReadAllAsync(import.StorageKey);
        return bytes is null ? null : new FileBytes(bytes, import.ContentType);
    }

    private static string Describe(Exception ex) => ex switch
    {
        AnthropicUnauthorizedException => "The server's Claude API key was rejected.",
        AnthropicRateLimitException => "Rate limited by the Claude API. Try again in a moment.",
        Anthropic5xxException => "The Claude API had a problem. Try again in a moment.",
        AnthropicApiException a => $"Claude API error: {a.Message}",
        AnthropicIOException => "Couldn't reach the Claude API.",
        _ => "Something went wrong running the assistant.",
    };
}
