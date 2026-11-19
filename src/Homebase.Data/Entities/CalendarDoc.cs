using Homebase.Data.Shared.Entities;

namespace Homebase.Data.Entities;

/// <summary>One calendar document (member, place, event, gap, holiday, accepted, proposal, settings, notes) as JSON.
/// The document shape is kept for now so the planner and tools don't change; entities can move to their own
/// tables later, one at a time.</summary>
public sealed class CalendarDoc : EntityBase, IHouseholdEntity
{
    public long HouseholdId { get; set; }
    public string Kind { get; set; } = "";
    public string DocId { get; set; } = "";
    public string Json { get; set; } = "";
}
