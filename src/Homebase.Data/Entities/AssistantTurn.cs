using Homebase.Data.Shared.Entities;

namespace Homebase.Data.Entities;

public enum TurnStatus { Queued, Running, Done, Stopped, Failed }

/// <summary>
/// One run of the assistant for a message: queued by the API, run by the turn worker. Its row carries the stop
/// flag (set by <c>POST …/cancel</c>, read by the worker between stream events and tool rounds) and counts toward
/// the user's turn rate limit.
/// </summary>
public sealed class AssistantTurn : EntityBase, IHouseholdEntity
{
    public long TurnId { get; set; }
    public long HouseholdId { get; set; }
    public long UserId { get; set; }
    public long ConversationId { get; set; }
    public TurnStatus Status { get; set; }
    public bool CancelRequested { get; set; }
    public decimal CostUsd { get; set; }
    /// <summary>Shown to the user when the turn failed or stopped early; never message content.</summary>
    public string? Error { get; set; }
    public DateTime? FinishedAtUtc { get; set; }
}
