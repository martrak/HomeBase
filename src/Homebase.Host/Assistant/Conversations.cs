using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic.Models.Messages;
using Homebase.Core;
using Homebase.Data.Entities;
using Homebase.Host.Files;

namespace Homebase.Host.Assistant;

/// <summary>A file attached to a user's message: the import plus, for Word, Excel and text files, the converted text.</summary>
public sealed record AttachedFile(long ImportId, string Name, string Kind, string? Text, bool Unreadable = false);

/// <summary>The stored shapes of <see cref="ConversationMessage.ContentJson"/>, per <see cref="MessageKind"/>.</summary>
/// <remarks><c>DateNote</c>: set when the household's date had moved on since the conversation's previous turn; Claude
/// sees it ahead of the message, the chat pane doesn't. Saved, so every later request sends the same history.
/// <c>RejectedNote</c>: the proposals this conversation had waiting, rejected because the user replied instead of
/// accepting them (<see cref="RejectedByReplyNote"/>); Claude sees it ahead of the message too.
/// <c>ReviewNote</c>: a proposal review in which everything was accepted. The app doesn't start a turn for it (the card
/// turns into follow-up suggestions instead of Claude replying), so it comes ahead of the user's next message.
/// <c>Auto</c>: auto mode was on: the reply's proposals, care plans aside, are applied as they're made (with Revert on the
/// card). Claude learns it from the tool results.</remarks>
public sealed record UserContent(string Text, List<AttachedFile> Files, string? DateNote = null, string? RejectedNote = null, string? ReviewNote = null, List<AcceptedNote>? Accepted = null, bool Auto = false);
public sealed record NoticeContent(string Text, string? DateNote = null, List<AcceptedNote>? Accepted = null, bool Auto = false);

/// <summary>
/// A proposal the user accepted since the previous message, shown in the chat as an "Added" note ahead of the message it
/// was saved with (the browser shows it as soon as it's accepted; this keeps it there after a reload). <c>Id</c> is the
/// proposal's, so a note for one applied in auto mode keeps its Revert. <c>Outcome</c> is set when it didn't go ahead
/// (rejected, reverted, withdrawn, ...): its card turned into a struck-through note rather than an "Added" one.
/// </summary>
public sealed record AcceptedNote(string Summary, string Type, string? Id = null, string? Outcome = null);

/// <summary>A file's bytes and type, for sending an image or PDF to Claude in the turn it was attached.</summary>
public sealed record FileBytes(byte[] Bytes, string ContentType);

/// <summary>
/// Turns stored messages into what Claude is sent and what the chat pane shows. Messages are saved exactly as the
/// API needs them, apart from attachments: the user's message stores import IDs, and the files are read only for
/// the turn they came with. In later turns each one is a one-line note, so a PDF isn't paid for (or sent) again.
/// </summary>
public static class Conversations
{
    private static readonly string[] ImageTypes = ["image/png", "image/jpeg", "image/gif", "image/webp"];

    /// <summary>Added after a turn the user stopped, so the next turn doesn't pick the stopped request back up.</summary>
    public const string StoppedNote = "[Homebase] The user stopped your reply here. Don't continue that request unless they ask again.";

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json.Web);

    /// <summary>The assistant's tool for closing a finished matter; handled by the turn processor, not the calendar.</summary>
    public const string EndTool = "end_conversation";
    public const string EndToolDescription =
        "End this conversation when the matter is finished: everything the user asked for is proposed or answered, nothing is waiting " +
        "for review, no follow_up question is open, and the user, in a message of their own (not a [Homebase] note), has said they're done. " +
        "It's refused otherwise. The chat shows a divider and the user's next " +
        "message starts a fresh conversation (you won't see this one). Call it on its own after your closing line; say nothing after it. " +
        "The user can remove the divider to keep going.";

    /// <summary>
    /// The request's messages, oldest first. A failed turn is left out whole (a refusal or an error can't be
    /// continued); a stopped one keeps what completed, and an assistant message whose tool calls never got results
    /// is dropped, so the history is always valid.
    /// </summary>
    public static async Task<List<JsonObject>> BuildHistoryAsync(IReadOnlyList<ConversationMessage> messages,
        IReadOnlyDictionary<long, TurnStatus> turns, long currentTurnId, Func<long, Task<FileBytes?>> readFile)
    {
        var history = new List<JsonObject>();
        foreach (var group in messages.OrderBy(m => m.Seq).GroupBy(m => m.TurnId))
        {
            var turnId = group.Key;
            // The conversation was ended here: what follows is a fresh chat.
            if (group.Any(m => m.Kind == MessageKind.End)) { history.Clear(); continue; }
            if (turnId is { } t && t != currentTurnId && turns.TryGetValue(t, out var status) && status == TurnStatus.Failed) continue;
            var part = new List<JsonObject>();
            foreach (var m in group)
            {
                switch (m.Kind)
                {
                    case MessageKind.User:
                        var user = JsonSerializer.Deserialize<UserContent>(m.ContentJson, Json.Web)!;
                        part.Add(Message("user", WithNote(WithNote(WithNote(turnId == currentTurnId ? await UserBlocksAsync(user, readFile) : EarlierUserBlocks(user), user.RejectedNote), user.ReviewNote), user.DateNote)));
                        break;
                    case MessageKind.Notice:
                        var notice = JsonSerializer.Deserialize<NoticeContent>(m.ContentJson, Json.Web)!;
                        part.Add(Message("user", WithNote(JsonValue.Create(notice.Text)!, notice.DateNote)));
                        break;
                    case MessageKind.Assistant:
                        part.Add(Message("assistant", JsonNode.Parse(m.ContentJson)!["content"]!.DeepClone()));
                        break;
                    case MessageKind.ToolResults:
                        part.Add(Message("user", JsonNode.Parse(m.ContentJson)!["results"]!.DeepClone()));
                        break;
                }
            }
            if (turnId != currentTurnId)
            {
                // Only the user's own message, nothing answered: leave the turn out.
                if (part.Count == 1) continue;
                // Claude asked for tools whose results were never saved.
                if (part[^1]["role"]!.GetValue<string>() == "assistant" && HasToolUse(part[^1])) part.RemoveAt(part.Count - 1);
                // Otherwise Claude would see the request as still open and carry on with it in the next turn.
                if (turnId is { } s && turns.TryGetValue(s, out var st) && st == TurnStatus.Stopped)
                    part.Add(Message("user", JsonValue.Create(StoppedNote)!));
            }
            history.AddRange(part);
        }
        return history;
    }

    /// <summary>The date-change note ahead of the message: its own text block, or a paragraph before plain text.</summary>
    private static JsonNode WithNote(JsonNode content, string? note)
    {
        if (string.IsNullOrEmpty(note)) return content;
        if (content is JsonArray blocks) { blocks.Insert(0, new JsonObject { ["type"] = "text", ["text"] = note }); return blocks; }
        return JsonValue.Create($"{note}\n\n{content.GetValue<string>()}")!;
    }

    /// <summary>
    /// Told to Claude on the first message of a new day in a conversation that began on an earlier one, so "today"
    /// and "tomorrow" (and the get_context it already read) aren't taken from the old date.
    /// </summary>
    public static string DateChangedNote(DateTime previousLocal, DateTime nowLocal, string timeZone)
    {
        static string Day(DateTime d) => $"{d.ToString("dddd", CultureInfo.InvariantCulture)} {HouseholdTime.FormatDate(d)}";
        return $"[Homebase] The date has changed since the last message in this conversation ({Day(previousLocal)}). " +
            $"It is now {Day(nowLocal)}, {nowLocal.ToString("HH:mm", CultureInfo.InvariantCulture)} ({timeZone}). Earlier mentions of \"today\", " +
            "\"tomorrow\" and the like meant the old date, and what get_context returned then is out of date: resolve dates from today, " +
            "and call get_context again before relying on upcoming events.";
    }

    /// <summary>
    /// Told to Claude ahead of a message the user sent while proposals from this conversation were waiting: replying
    /// instead of accepting rejects them, and a follow-up proposal takes the old card's place in the pane.
    /// </summary>
    public static string RejectedByReplyNote(IEnumerable<string> summaries) =>
        "[Homebase] The user replied instead of accepting, so these waiting proposals were rejected: " +
        string.Join(", ", summaries.Select(s => $"'{s}'")) + ". If their message changes one or still wants it, propose it again " +
        "(with the change) in this reply: the new card takes the old one's place. Don't withdraw them; they're already gone.";

    /// <summary>
    /// The proposals made in the conversation since its latest end-of-conversation divider (the chat Claude can still
    /// see), from the turns before <paramref name="beforeTurnId"/>.
    /// </summary>
    public static List<string> CurrentChatProposals(IReadOnlyList<ConversationMessage> messages, long beforeTurnId)
    {
        var ids = new List<string>();
        foreach (var m in messages.OrderBy(m => m.Seq))
        {
            if (m.TurnId == beforeTurnId) break;
            if (m.Kind == MessageKind.End) { ids.Clear(); continue; }
            if (m.Kind != MessageKind.ToolResults || JsonNode.Parse(m.ContentJson)?["proposals"] is not JsonArray list) continue;
            foreach (var p in list)
                if (p?["id"]?.GetValue<string>() is { } id && !ids.Contains(id)) ids.Add(id);
        }
        return ids;
    }

    private static JsonObject Message(string role, JsonNode content) => new() { ["role"] = role, ["content"] = content };

    private static bool HasToolUse(JsonObject message) =>
        message["content"] is JsonArray blocks && blocks.Any(b => b?["type"]?.GetValue<string>() == "tool_use");

    private static string Label(AttachedFile f) => f.Kind switch
    {
        "docx" => "Word document",
        "xlsx" => "spreadsheet",
        "text" => "text",
        "pdf" => "PDF",
        "image" => "image",
        _ => "file",
    };

    /// <summary>The message with its attachments, for the turn they came with.</summary>
    private static async Task<JsonNode> UserBlocksAsync(UserContent user, Func<long, Task<FileBytes?>> readFile)
    {
        if (user.Files.Count == 0) return JsonValue.Create(user.Text)!;
        var blocks = new JsonArray();
        var listed = new List<string>();
        foreach (var f in user.Files)
        {
            var sourceRef = ImportService.SourceRef(f.ImportId);
            if (f.Text is not null)
            {
                blocks.Add(new JsonObject { ["type"] = "text", ["text"] = $"<file source_ref=\"{sourceRef}\" name=\"{Attr(f.Name)}\">\n{f.Text}\n</file>" });
                listed.Add($"- {sourceRef} ({Label(f)}: {f.Name})");
                continue;
            }
            var file = f.Kind is "image" or "pdf" && !f.Unreadable ? await readFile(f.ImportId) : null;
            if (f.Kind == "image" && file is not null && ImageTypes.Contains(file.ContentType))
            {
                blocks.Add(new JsonObject
                {
                    ["type"] = "image",
                    ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = file.ContentType, ["data"] = Convert.ToBase64String(file.Bytes) },
                });
                listed.Add($"- {sourceRef} (image: {f.Name})");
            }
            else if (f.Kind == "pdf" && file is not null)
            {
                blocks.Add(new JsonObject
                {
                    ["type"] = "document",
                    ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = "application/pdf", ["data"] = Convert.ToBase64String(file.Bytes) },
                    ["title"] = f.Name,
                });
                listed.Add($"- {sourceRef} (PDF: {f.Name})");
            }
            else if (f.Kind == "image")
                listed.Add($"- {sourceRef} ({f.Name}: this image format can't be read; ask for a PNG or JPEG)");
            else if (f.Kind == "pdf")
                listed.Add($"- {sourceRef} ({f.Name}: the file is no longer kept)");
            else
                listed.Add($"- {sourceRef} ({f.Name}: unsupported file type)");
        }
        var ask = string.IsNullOrWhiteSpace(user.Text) ? "Import the events from these files." : user.Text.Trim();
        blocks.Add(new JsonObject { ["type"] = "text", ["text"] = $"{ask}\n\nAttached files (use each one's source_ref as source_ref):\n{string.Join('\n', listed)}" });
        return blocks;
    }

    /// <summary>A message from an earlier turn: its files are notes now (Claude already has what it took from them).</summary>
    private static JsonNode EarlierUserBlocks(UserContent user)
    {
        if (user.Files.Count == 0) return JsonValue.Create(user.Text)!;
        var notes = user.Files.Select(f => $"[imported earlier: {f.Name}, {ImportService.SourceRef(f.ImportId)}]");
        var ask = string.IsNullOrWhiteSpace(user.Text) ? "Import the events from these files." : user.Text.Trim();
        return JsonValue.Create($"{ask}\n\n{string.Join('\n', notes)}")!;
    }

    private static string Attr(string s) => s.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;");

    // ------------------------------------------------------------------ SDK types

    public static MessageParam ToParam(JsonObject message)
    {
        var raw = ToRaw(message);
        return message["role"]!.GetValue<string>() == "assistant" ? AssistantMessageParam.FromRawUnchecked(raw) : UserMessageParam.FromRawUnchecked(raw);
    }

    public static Dictionary<string, JsonElement> ToRaw(JsonObject obj) =>
        obj.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value));

    /// <summary>
    /// Claude's reply as the assistant message to send back: text, thinking (signature intact, even when its text is
    /// empty), redacted thinking and tool calls, each with only the fields a request accepts.
    /// </summary>
    public static JsonArray AssistantContent(Message reply)
    {
        var blocks = new JsonArray();
        foreach (var block in reply.Content)
        {
            if (block.TryPickText(out var text)) blocks.Add(new JsonObject { ["type"] = "text", ["text"] = text.Text });
            else if (block.TryPickThinking(out var thinking)) blocks.Add(new JsonObject { ["type"] = "thinking", ["thinking"] = thinking.Thinking, ["signature"] = thinking.Signature });
            else if (block.TryPickRedactedThinking(out var redacted)) blocks.Add(new JsonObject { ["type"] = "redacted_thinking", ["data"] = redacted.Data });
            else if (block.TryPickToolUse(out var use))
                blocks.Add(new JsonObject { ["type"] = "tool_use", ["id"] = use.ID, ["name"] = use.Name, ["input"] = JsonSerializer.SerializeToNode(use.Input) });
        }
        return blocks;
    }

    // ------------------------------------------------------------------ the chat pane

    /// <summary>
    /// What the chat pane shows for a conversation, in the same shape the browser builds from live turn events:
    /// user messages, notes from the app, Claude's text, tool status lines, proposal cards and errors.
    /// </summary>
    private static void AddAccepted(List<JsonObject> items, List<AcceptedNote>? accepted)
    {
        foreach (var a in accepted ?? [])
        {
            var item = new JsonObject { ["kind"] = "accepted", ["summary"] = a.Summary, ["type"] = a.Type };
            if (a.Id is not null) item["id"] = a.Id;
            if (a.Outcome is not null) item["outcome"] = a.Outcome;
            items.Add(item);
        }
    }

    public static List<JsonObject> PaneItems(IReadOnlyList<ConversationMessage> messages, IReadOnlyList<AssistantTurn> turns)
    {
        var items = new List<JsonObject>();
        var errors = turns.Where(t => t.Error is not null).ToDictionary(t => t.TurnId, t => t.Error!);
        var pendingTools = new Dictionary<string, JsonObject>();
        foreach (var group in messages.OrderBy(m => m.Seq).GroupBy(m => m.TurnId))
        {
            foreach (var m in group)
            {
                switch (m.Kind)
                {
                    case MessageKind.User:
                        var user = JsonSerializer.Deserialize<UserContent>(m.ContentJson, Json.Web)!;
                        AddAccepted(items, user.Accepted);
                        items.Add(new JsonObject { ["kind"] = "user", ["text"] = user.Text, ["files"] = new JsonArray(user.Files.Select(f => (JsonNode)JsonValue.Create(f.Name)!).ToArray()) });
                        break;
                    case MessageKind.Notice:
                        var notice = JsonSerializer.Deserialize<NoticeContent>(m.ContentJson, Json.Web)!;
                        AddAccepted(items, notice.Accepted);
                        items.Add(new JsonObject { ["kind"] = "notice", ["text"] = notice.Text });
                        break;
                    case MessageKind.End:
                        items.Add(new JsonObject { ["kind"] = "end" });
                        break;
                    case MessageKind.Assistant:
                        foreach (var block in JsonNode.Parse(m.ContentJson)!["content"]!.AsArray())
                        {
                            var type = block!["type"]!.GetValue<string>();
                            if (type == "text")
                            {
                                var text = block["text"]!.GetValue<string>();
                                if (items.Count > 0 && items[^1]["kind"]!.GetValue<string>() == "assistant")
                                    items[^1]["text"] = items[^1]["text"]!.GetValue<string>() + text;
                                else
                                    items.Add(new JsonObject { ["kind"] = "assistant", ["text"] = text });
                            }
                            else if (type == "tool_use")
                            {
                                // Marked failed until its result is found: a call that never got one didn't run.
                                var tool = new JsonObject { ["kind"] = "tool", ["name"] = block["name"]!.GetValue<string>(), ["input"] = block["input"]!.ToJsonString(), ["done"] = true, ["isError"] = true };
                                pendingTools[block["id"]!.GetValue<string>()] = tool;
                                items.Add(tool);
                            }
                        }
                        break;
                    case MessageKind.ToolResults:
                        var node = JsonNode.Parse(m.ContentJson)!;
                        foreach (var r in node["results"]!.AsArray())
                            if (pendingTools.Remove(r!["tool_use_id"]!.GetValue<string>(), out var tool)) tool["isError"] = r["is_error"]?.GetValue<bool>() == true;
                        if (node["proposals"] is JsonArray { Count: > 0 } proposals)
                            items.Add(new JsonObject { ["kind"] = "proposals", ["items"] = proposals.DeepClone() });
                        break;
                }
            }
            if (group.Key is { } turnId && errors.TryGetValue(turnId, out var error)) items.Add(new JsonObject { ["kind"] = "error", ["text"] = error });
        }
        return items;
    }

    /// <summary>Whether the turn's message was sent with auto mode on.</summary>
    public static bool IsAuto(ConversationMessage? message) => message?.Kind switch
    {
        MessageKind.User => JsonSerializer.Deserialize<UserContent>(message.ContentJson, Json.Web)!.Auto,
        MessageKind.Notice => JsonSerializer.Deserialize<NoticeContent>(message.ContentJson, Json.Web)!.Auto,
        _ => false,
    };

    /// <summary>
    /// The proposals listed in a propose_* tool result (<c>{ proposals: [{ proposal_id, summary, type, status }] }</c>).
    /// The status tells the pane whether a card waits for review (pending) or was applied in auto mode.
    /// </summary>
    public static JsonArray ProposalsIn(string text)
    {
        var list = new JsonArray();
        try
        {
            if (JsonNode.Parse(text)?["proposals"] is not JsonArray proposals) return list;
            foreach (var p in proposals)
                if (p?["proposal_id"] is JsonValue id && id.TryGetValue<string>(out var pid))
                    list.Add(new JsonObject
                    {
                        ["id"] = pid,
                        ["summary"] = p["summary"]?.GetValue<string>() ?? "",
                        ["type"] = p["type"]?.GetValue<string>() ?? "",
                        ["status"] = p["status"]?.GetValue<string>() ?? ProposalStatus.Pending,
                    });
        }
        catch (JsonException) { }
        return list;
    }
}
