using Homebase.Data.Shared.Entities;

namespace Homebase.Data.Entities;

/// <summary>What a stored message is, for rebuilding both the Claude request and the chat pane.</summary>
public enum MessageKind
{
    /// <summary>The user's message: <c>{ text, files }</c>. Files are import IDs plus converted text, never bytes.</summary>
    User,
    /// <summary>A [Homebase] note from the app, e.g. a review result. Sent to Claude as a user message.</summary>
    Notice,
    /// <summary>Claude's reply content, exactly as returned (thinking blocks included).</summary>
    Assistant,
    /// <summary>The tool results answering the assistant message before it, plus each call's outcome for the pane.</summary>
    ToolResults,
    /// <summary>
    /// The assistant ended the conversation (end_conversation): the pane shows a divider, and the next message starts
    /// a fresh chat for Claude (nothing before it is sent). <c>{}</c>. Removed if the user chooses to keep going.
    /// </summary>
    End,
}

/// <summary>One message of a conversation, in order (<see cref="Seq"/>).</summary>
public sealed class ConversationMessage : EntityBase, IHouseholdEntity
{
    public long ConversationMessageId { get; set; }
    public long ConversationId { get; set; }
    public long HouseholdId { get; set; }
    public int Seq { get; set; }
    public long? TurnId { get; set; }
    public MessageKind Kind { get; set; }
    /// <summary>JSON; its shape depends on <see cref="Kind"/>.</summary>
    public string ContentJson { get; set; } = "{}";
}
