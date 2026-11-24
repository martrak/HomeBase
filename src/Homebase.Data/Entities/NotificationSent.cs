using Homebase.Data.Shared.Entities;

namespace Homebase.Data.Entities;

/// <summary>
/// A notification already sent to a user in a household ("morning:2026-11-24", "leave:evt@...:20261124T1510"), so
/// each goes out once. Pruned after a few days.
/// </summary>
public sealed class NotificationSent : IHouseholdEntity
{
    public long HouseholdId { get; set; }
    public long UserId { get; set; }
    public string Key { get; set; } = "";
    public DateTime SentAtUtc { get; set; }
}
