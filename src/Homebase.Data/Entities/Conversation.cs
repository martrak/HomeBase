using Homebase.Data.Shared.Entities;

namespace Homebase.Data.Entities;

/// <summary>
/// One person's chat with the assistant. Each person's conversations are their own: other members of the
/// household can't read them. "New chat" closes the open one; the sweep deletes conversations after 30 days
/// without activity.
/// </summary>
public sealed class Conversation : EntityBase, IHouseholdEntity
{
    public long ConversationId { get; set; }
    public long HouseholdId { get; set; }
    public long UserId { get; set; }
    public DateTime LastActivityUtc { get; set; }
    public DateTime? ClosedAtUtc { get; set; }
    /// <summary>Estimated cost of the whole conversation, US$, from list prices.</summary>
    public decimal CostUsd { get; set; }
}
