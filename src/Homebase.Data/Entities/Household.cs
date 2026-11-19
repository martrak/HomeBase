using Homebase.Data.Shared.Entities;

namespace Homebase.Data.Entities;

/// <summary>One family. Its row is also the household's write lock: a write starts with
/// <c>SELECT … FOR UPDATE</c> on it, so writes within a household take turns.</summary>
public sealed class Household : EntityBase
{
    public long HouseholdId { get; set; }
    public string Name { get; set; } = "";
    /// <summary>IANA or Windows time zone ID, taken from the browser when the household is created.</summary>
    public string TimeZone { get; set; } = "";
    /// <summary>Last change-log sequence number used. Only changed while the row is locked.</summary>
    public long LastSeq { get; set; }
    /// <summary>Bumped by every committed write that changed something; see <see cref="HouseholdWrite"/>.</summary>
    public long Version { get; set; }
    /// <summary>Hidden monthly ceiling on assistant cost, US$; null means the default ($25). Raised per household
    /// without a deploy.</summary>
    public decimal? AssistantCeilingUsd { get; set; }
}
