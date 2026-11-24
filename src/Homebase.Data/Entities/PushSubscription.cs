using Homebase.Data.Shared.Entities;

namespace Homebase.Data.Entities;

/// <summary>
/// One device's web push subscription (a phone's Home Screen app, a browser), for a user. The endpoint is the push
/// service's URL for that device; p256dh and auth are its keys, used to encrypt what's sent. A device that's gone
/// (the push service answers 404/410) is deleted.
/// </summary>
public sealed class PushSubscription : EntityBase
{
    public long PushSubscriptionId { get; set; }
    public long UserId { get; set; }
    public string Endpoint { get; set; } = "";
    public string P256dh { get; set; } = "";
    public string Auth { get; set; } = "";
    public string? UserAgent { get; set; }
    public DateTime? LastSentAtUtc { get; set; }
}
