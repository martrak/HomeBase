using Homebase.Data.Shared.Entities;

namespace Homebase.Data.Entities;

/// <summary>The user-facing history (and undo): a <c>Homebase.Core.ChangeEntry</c> as JSON, numbered per household.
/// The audit fields are the row-level record; both are kept.</summary>
public sealed class ChangeLogEntry : EntityBase, IHouseholdEntity
{
    public long HouseholdId { get; set; }
    public long Seq { get; set; }
    public string Json { get; set; } = "";
}
