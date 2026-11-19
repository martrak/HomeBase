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
}
