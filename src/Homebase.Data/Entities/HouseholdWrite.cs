using Homebase.Data.Shared.Entities;

namespace Homebase.Data.Entities;

/// <summary>
/// One committed write to a household: its version and which kinds of entity changed. Devices learn about
/// changes by version: pushed as <c>{ version, entities }</c>, or fetched with <c>GET /api/sync?since=</c>.
/// Kept separate from the change log because proposal updates (and expiry) aren't in the change log.
/// Old rows are pruned by the expiry sweep.
/// </summary>
public sealed class HouseholdWrite : IHouseholdEntity
{
    public long HouseholdId { get; set; }
    public long Version { get; set; }
    /// <summary>Comma-separated entity kinds, e.g. "event,proposal".</summary>
    public string Entities { get; set; } = "";
    public DateTime AtUtc { get; set; }
}
