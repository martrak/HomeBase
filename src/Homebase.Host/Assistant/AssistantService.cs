using System.Text.Json.Nodes;
using Homebase.Data;
using Homebase.Data.Entities;
using Homebase.Data.Shared;
using Homebase.Host.Logging;
using Homebase.Host.Web;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Host.Assistant;

/// <summary>
/// A message for the assistant: text, attached files (already uploaded), and whether it's a note from the app.
/// <c>ReviewNote</c>: a proposal review the app held back (everything accepted, so no reply was needed), told to Claude
/// ahead of this message instead.
/// </summary>
/// <c>Accepted</c>: the proposals accepted since the previous message, kept with this one so their "Added" notes stay in the chat.
/// <c>Auto</c>: auto mode was on when it was sent, so the reply's proposals (other than care plans) are applied as they're made.
public sealed record TurnRequest(string? Text, List<TurnFileRequest>? Files, bool Notice = false, string? ReviewNote = null, List<AcceptedNote>? Accepted = null, bool Auto = false);
/// <summary>Reopen: <c>Discard</c> confirms deleting the messages after the latest divider.</summary>
public sealed record ContinueRequest(bool Discard = false);

/// <summary>An uploaded import, with the browser's converted text for Word, Excel and text files.</summary>
public sealed record TurnFileRequest(long ImportId, string? Text, bool Unreadable = false);

/// <summary>
/// The API side of the assistant: checks a message, saves it, and queues the turn (<see cref="ITurnQueue"/>);
/// reads back a person's current conversation; stops turns; starts new chats. Never calls Claude itself.
/// </summary>
public sealed class AssistantService(
    HomebaseDbContext db,
    ICurrentUserService user,
    ITurnQueue queue,
    TurnCancellations cancellations,
    UsageLedger usage,
    AssistantOptions options,
    TimeProvider clock,
    ICallSiteLogger<AssistantService> log)
{
    public const int MaxFiles = 20;
    public const int MaxMessageChars = 200_000;
    public const long MaxMessageBytes = 10L * 1024 * 1024;

    private static string Clip(string? s, int max) => (s ?? "").Length > max ? s![..max] : s ?? "";

    private long UserId => user.UserId ?? throw new ApiException(401, "Not signed in.");
    private long HouseholdId => user.HouseholdId ?? throw new ApiException(403, "No household.");

    /// <summary>Queues a turn and returns its ID, or null for an app note when no conversation is under way.</summary>
    public async Task<object?> StartAsync(TurnRequest request, CancellationToken ct)
    {
        var text = request.Text?.Trim() ?? "";
        var fileRequests = request.Files ?? [];
        if (text.Length == 0 && fileRequests.Count == 0) throw new ApiException(400, "Write a message or attach a file.");
        if (!options.Configured) throw new ApiException(503, AssistantOptions.NotConfigured);
        if (request.Notice && fileRequests.Count > 0) throw new ApiException(400, "Notes from the app can't carry files.");
        var reviewNote = request.ReviewNote?.Trim();
        if (string.IsNullOrEmpty(reviewNote) || request.Notice) reviewNote = null;
        else if (!reviewNote.StartsWith("[Homebase] ", StringComparison.Ordinal) || reviewNote.Length > 4000) throw new ApiException(400, "Invalid review note.");
        var accepted = request.Accepted?.Take(20).Select(a => new AcceptedNote(Clip(a.Summary, 300), Clip(a.Type, 40), a.Id is null ? null : Clip(a.Id, 40), a.Outcome is null ? null : Clip(a.Outcome, 20))).ToList();
        if (accepted is { Count: 0 }) accepted = null;
        if (fileRequests.Count > MaxFiles) throw new ApiException(400, $"Attach at most {MaxFiles} files to one message.");
        if (text.Length + fileRequests.Sum(f => f.Text?.Length ?? 0) > MaxMessageChars)
            throw new ApiException(400, $"The attached text is over {MaxMessageChars:N0} characters. Send the files separately.");

        var userId = UserId;
        var householdId = HouseholdId;
        var conversation = await db.Conversations.Where(c => c.UserId == userId && c.ClosedAtUtc == null)
            .OrderByDescending(c => c.ConversationId).FirstOrDefaultAsync(ct);
        if (request.Notice && conversation is null) return null;
        // A note from the app doesn't reopen a conversation that ended (it would start a new chat on its own).
        var idle = conversation is not null && IdleEnded(conversation) && await LastKindAsync(conversation.ConversationId, ct) is { } k && k != MessageKind.End;
        if (request.Notice && (idle || await LastKindAsync(conversation!.ConversationId, ct) == MessageKind.End)) return null;

        if (await db.AssistantTurns.AnyAsync(t => t.UserId == userId && (t.Status == TurnStatus.Queued || t.Status == TurnStatus.Running), ct))
            throw new ApiException(409, "The assistant is still answering your last message.");
        var hourAgo = clock.GetUtcNow().UtcDateTime.AddHours(-1);
        // App notes (review results) aren't the person writing, so they don't count. A turn whose messages were deleted
        // (Reopen) still does.
        var sentLastHour = await db.AssistantTurns.CountAsync(t => t.UserId == userId && t.CreatedAtUtc > hourAgo
            && !db.ConversationMessages.Any(m => m.TurnId == t.TurnId && m.Kind == MessageKind.Notice), ct);
        if (!request.Notice && sentLastHour >= options.TurnsPerHour)
        {
            log.LogWarning("Turn rate limit reached: UserId={UserId}", [userId]);
            throw new ApiException(429, "You've sent a lot of messages in the last hour. Try again in a little while.");
        }
        if (await usage.OverCeilingAsync(householdId, ct)) throw new ApiException(403, AssistantOptions.Paused);

        var files = await AttachedFilesAsync(fileRequests, ct);

        var now = clock.GetUtcNow().UtcDateTime;
        if (conversation is null)
        {
            conversation = new Conversation { UserId = userId, LastActivityUtc = now };
            db.Conversations.Add(conversation);
            await db.SaveChangesAsync(ct);
        }
        conversation.LastActivityUtc = now;
        var turn = new AssistantTurn { UserId = userId, ConversationId = conversation.ConversationId, Status = TurnStatus.Queued };
        db.AssistantTurns.Add(turn);
        await db.SaveChangesAsync(ct);

        var seq = await db.ConversationMessages.Where(m => m.ConversationId == conversation.ConversationId).MaxAsync(m => (int?)m.Seq, ct) ?? 0;
        if (idle)
        {
            // Idle too long: the divider goes in ahead of this message, with the turn before it, so this starts a fresh chat.
            var previousTurn = await db.AssistantTurns.Where(t => t.ConversationId == conversation.ConversationId && t.TurnId < turn.TurnId)
                .MaxAsync(t => (long?)t.TurnId, ct);
            db.ConversationMessages.Add(new ConversationMessage
            {
                ConversationId = conversation.ConversationId, Seq = ++seq, TurnId = previousTurn, Kind = MessageKind.End, ContentJson = "{}",
            });
        }
        db.ConversationMessages.Add(new ConversationMessage
        {
            ConversationId = conversation.ConversationId,
            Seq = seq + 1,
            TurnId = turn.TurnId,
            Kind = request.Notice ? MessageKind.Notice : MessageKind.User,
            ContentJson = request.Notice ? Conversations.Serialize(new NoticeContent(text, Accepted: accepted, Auto: request.Auto)) : Conversations.Serialize(new UserContent(text, files, ReviewNote: reviewNote, Accepted: accepted, Auto: request.Auto)),
        });
        await db.SaveChangesAsync(ct);

        await queue.EnqueueAsync(new TurnJob(turn.TurnId, userId, householdId), ct);
        log.LogInformation("Turn queued: TurnId={TurnId} ConversationId={ConversationId} Files={Files}", [turn.TurnId, conversation.ConversationId, files.Count]);
        return new { turnId = turn.TurnId, conversationId = conversation.ConversationId, ended = idle };
    }

    /// <summary>No turn for <see cref="AssistantOptions.IdleEndAfter"/>: the conversation is over (shown, not yet saved).</summary>
    private bool IdleEnded(Conversation c) => clock.GetUtcNow().UtcDateTime - c.LastActivityUtc > options.IdleEndAfter;

    /// <summary>The imports must be this household's, uploaded and still kept; together at most 10 MB.</summary>
    private async Task<List<AttachedFile>> AttachedFilesAsync(List<TurnFileRequest> requests, CancellationToken ct)
    {
        if (requests.Count == 0) return [];
        var ids = requests.Select(f => f.ImportId).Distinct().ToList();
        var imports = await db.Imports.Where(i => ids.Contains(i.ImportId)).ToDictionaryAsync(i => i.ImportId, ct);
        var files = new List<AttachedFile>();
        foreach (var f in requests)
        {
            if (!imports.TryGetValue(f.ImportId, out var import) || import.Status is not (ImportStatus.Uploaded or ImportStatus.Settled))
                throw new ApiException(400, "An attached file wasn't uploaded or is no longer kept. Attach it again.");
            files.Add(new AttachedFile(import.ImportId, import.OriginalName, KindOf(import), f.Text, f.Unreadable));
        }
        if (imports.Values.Sum(i => i.SizeBytes) > MaxMessageBytes)
            throw new ApiException(400, "Attachments are over 10 MB in total. Remove some or send them separately.");
        return files;
    }

    private static string KindOf(Import import)
    {
        if (import.ContentType.StartsWith("image/", StringComparison.Ordinal)) return "image";
        if (import.ContentType == "application/pdf") return "pdf";
        var ext = Path.GetExtension(import.OriginalName).ToLowerInvariant();
        return ext switch { ".docx" => "docx", ".xlsx" or ".xls" => "xlsx", _ => "text" };
    }

    /// <summary>The stop button. The worker sees the flag between rounds; locally it also stops the stream at once.</summary>
    public async Task CancelAsync(long turnId, CancellationToken ct)
    {
        var userId = UserId;
        var turn = await db.AssistantTurns.SingleOrDefaultAsync(t => t.TurnId == turnId && t.UserId == userId, ct)
            ?? throw new ApiException(404, "Unknown turn.");
        if (turn.Status is TurnStatus.Queued or TurnStatus.Running)
        {
            turn.CancelRequested = true;
            await db.SaveChangesAsync(ct);
            cancellations.Cancel(turnId);
        }
    }

    /// <summary>The person's open conversation: the chat pane's items, its cost, and the turn still running, if any.</summary>
    public async Task<object> CurrentAsync(CancellationToken ct)
    {
        var userId = UserId;
        var conversation = await db.Conversations.Where(c => c.UserId == userId && c.ClosedAtUtc == null)
            .OrderByDescending(c => c.ConversationId).FirstOrDefaultAsync(ct);
        if (conversation is null) return new { conversationId = (long?)null, items = Array.Empty<object>(), cost = 0m, runningTurnId = (long?)null, configured = options.Configured, showCost = options.ShowCost };
        var messages = await db.ConversationMessages.Where(m => m.ConversationId == conversation.ConversationId).OrderBy(m => m.Seq).ToListAsync(ct);
        var turns = await db.AssistantTurns.Where(t => t.ConversationId == conversation.ConversationId).ToListAsync(ct);
        var running = turns.Where(t => t.Status is TurnStatus.Queued or TurnStatus.Running).Select(t => (long?)t.TurnId).FirstOrDefault();
        var items = Conversations.PaneItems(messages, turns);
        // Idle too long: show where it ended. The divider is saved when the next message is sent (or dropped by Reopen).
        if (running is null && messages.Count > 0 && messages[^1].Kind != MessageKind.End && IdleEnded(conversation))
            items.Add(new JsonObject { ["kind"] = "end" });
        return new
        {
            conversationId = (long?)conversation.ConversationId,
            items,
            cost = conversation.CostUsd,
            runningTurnId = running,
            configured = options.Configured,
            showCost = options.ShowCost,
        };
    }

    private Task<MessageKind?> LastKindAsync(long conversationId, CancellationToken ct) =>
        db.ConversationMessages.Where(m => m.ConversationId == conversationId).OrderByDescending(m => m.Seq)
            .Select(m => (MessageKind?)m.Kind).FirstOrDefaultAsync(ct);

    /// <summary>
    /// The user ends the conversation by hand: the same divider the assistant's end_conversation saves, so the next
    /// message starts a fresh chat (and Reopen works as usual). Nothing happens if it's already ended or empty.
    /// </summary>
    public async Task EndAsync(CancellationToken ct)
    {
        var userId = UserId;
        var conversation = await db.Conversations.Where(c => c.UserId == userId && c.ClosedAtUtc == null)
            .OrderByDescending(c => c.ConversationId).FirstOrDefaultAsync(ct);
        if (conversation is null) return;
        if (await db.AssistantTurns.AnyAsync(t => t.ConversationId == conversation.ConversationId && (t.Status == TurnStatus.Queued || t.Status == TurnStatus.Running), ct))
            throw new ApiException(409, "The assistant is still answering. Stop it or wait until it's done.");
        var last = await db.ConversationMessages.Where(m => m.ConversationId == conversation.ConversationId)
            .OrderByDescending(m => m.Seq).FirstOrDefaultAsync(ct);
        if (last is null || last.Kind == MessageKind.End) return;
        db.ConversationMessages.Add(new ConversationMessage
        {
            ConversationId = conversation.ConversationId, Seq = last.Seq + 1, TurnId = last.TurnId, Kind = MessageKind.End, ContentJson = "{}",
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Reopen on the latest end-of-conversation divider, so the next message carries on the conversation before it.
    /// While the divider is the last thing, it's just removed (an idle ending, not saved yet, restarts the idle clock).
    /// After more messages, <paramref name="discard"/> must be set: those messages are deleted (the user confirmed),
    /// along with the divider. Their turns stay (for the rate limit); proposals they made stay in the household's list.
    /// </summary>
    public async Task ContinueAsync(bool discard, CancellationToken ct)
    {
        var userId = UserId;
        var conversation = await db.Conversations.Where(c => c.UserId == userId && c.ClosedAtUtc == null)
            .OrderByDescending(c => c.ConversationId).FirstOrDefaultAsync(ct);
        if (conversation is null) return;
        var messages = await db.ConversationMessages.Where(m => m.ConversationId == conversation.ConversationId).OrderBy(m => m.Seq).ToListAsync(ct);
        var last = messages.LastOrDefault();
        if (last?.Kind == MessageKind.End) db.ConversationMessages.Remove(last);
        else if (!discard)
        {
            // An idle ending isn't saved: keeping going restarts the idle clock.
            if (!IdleEnded(conversation)) throw new ApiException(409, "Reopening deletes the messages after the divider. Confirm it first.");
        }
        else
        {
            if (await db.AssistantTurns.AnyAsync(t => t.ConversationId == conversation.ConversationId && (t.Status == TurnStatus.Queued || t.Status == TurnStatus.Running), ct))
                throw new ApiException(409, "The assistant is still answering. Try again when it's done.");
            var end = messages.LastOrDefault(m => m.Kind == MessageKind.End) ?? throw new ApiException(409, "There's no earlier conversation to reopen.");
            db.ConversationMessages.RemoveRange(messages.Where(m => m.Seq >= end.Seq));
            log.LogInformation("Conversation reopened, later messages deleted: ConversationId={ConversationId} Deleted={Deleted}",
                [conversation.ConversationId, messages.Count(m => m.Seq > end.Seq)]);
        }
        conversation.LastActivityUtc = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>"New chat": closes the open conversation (stopping its turn, if one is running).</summary>
    public async Task NewChatAsync(CancellationToken ct)
    {
        var userId = UserId;
        var open = await db.Conversations.Where(c => c.UserId == userId && c.ClosedAtUtc == null).ToListAsync(ct);
        foreach (var c in open) c.ClosedAtUtc = clock.GetUtcNow().UtcDateTime;
        var running = await db.AssistantTurns.Where(t => t.UserId == userId && (t.Status == TurnStatus.Queued || t.Status == TurnStatus.Running)).ToListAsync(ct);
        foreach (var t in running) t.CancelRequested = true;
        await db.SaveChangesAsync(ct);
        foreach (var t in running) cancellations.Cancel(t.TurnId);
    }
}
