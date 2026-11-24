using Homebase.Data;
using Homebase.Data.Entities;
using Homebase.Host.Web;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Host.Notifications;

/// <summary>A person's notification settings in this household, and how many devices get them.</summary>
public sealed record PushSettings(string PublicKey, string? MorningAt, int? LeaveMinutes, string? MemberId, int Devices);

public sealed record PushSubscribeRequest(string? Endpoint, string? P256dh, string? Auth);
public sealed record PushPrefsRequest(string? MorningAt, int? LeaveMinutes);

/// <summary>
/// Notifications for the signed-in person: their devices (push subscriptions belong to the user, so every household
/// they're in can reach them) and, per household, when they want the morning summary and leave reminders.
/// </summary>
public sealed class PushService(HomebaseDbContext db, VapidKeys keys, WebPushSender sender, ILogger<PushService> log)
{
    public static readonly TimeOnly DefaultMorning = new(7, 0);
    public const int DefaultLeaveMinutes = 15;

    public async Task<PushSettings> SettingsAsync(long userId, long householdId, CancellationToken ct)
    {
        var m = await Membership(userId, householdId, ct);
        var devices = await db.PushSubscriptions.CountAsync(s => s.UserId == userId, ct);
        return new PushSettings(keys.PublicKey, m.MorningSummaryAt?.ToString("HH:mm"), m.LeaveReminderMinutes, m.MemberId, devices);
    }

    /// <summary>Adds (or moves to this user) a device. The first device turns both notifications on at their defaults.</summary>
    public async Task<PushSettings> SubscribeAsync(long userId, long householdId, PushSubscribeRequest r, string? userAgent, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(r.Endpoint) || string.IsNullOrWhiteSpace(r.P256dh) || string.IsNullOrWhiteSpace(r.Auth))
            throw new ApiException(400, "Missing the device's push details.");
        if (!WebPushSender.IsPushEndpoint(r.Endpoint)) throw new ApiException(400, "That isn't a push service this server sends to.");
        if (r.Endpoint.Length > 2000 || r.P256dh.Length > 200 || r.Auth.Length > 100) throw new ApiException(400, "The device's push details are too long.");

        var existing = await db.PushSubscriptions.SingleOrDefaultAsync(s => s.Endpoint == r.Endpoint, ct);
        if (existing is null) db.PushSubscriptions.Add(existing = new PushSubscription { Endpoint = r.Endpoint });
        existing.UserId = userId;
        existing.P256dh = r.P256dh;
        existing.Auth = r.Auth;
        existing.UserAgent = userAgent is { Length: > 500 } ua ? ua[..500] : userAgent;

        var m = await Membership(userId, householdId, ct);
        if (m.MorningSummaryAt is null && m.LeaveReminderMinutes is null)
        {
            m.MorningSummaryAt = DefaultMorning;
            m.LeaveReminderMinutes = DefaultLeaveMinutes;
        }
        await db.SaveChangesAsync(ct);
        return await SettingsAsync(userId, householdId, ct);
    }

    public async Task UnsubscribeAsync(long userId, string? endpoint, CancellationToken ct) =>
        await db.PushSubscriptions.Where(s => s.UserId == userId && s.Endpoint == endpoint).ExecuteDeleteAsync(ct);

    public async Task<PushSettings> SavePrefsAsync(long userId, long householdId, PushPrefsRequest r, CancellationToken ct)
    {
        var m = await Membership(userId, householdId, ct);
        if (r.MorningAt is null) m.MorningSummaryAt = null;
        else if (TimeOnly.TryParse(r.MorningAt, System.Globalization.CultureInfo.InvariantCulture, out var at)) m.MorningSummaryAt = new TimeOnly(at.Hour, at.Minute);
        else throw new ApiException(400, "The morning time isn't a time.");
        if (r.LeaveMinutes is < 1 or > 120) throw new ApiException(400, "Leave reminders are 1 to 120 minutes before.");
        m.LeaveReminderMinutes = r.LeaveMinutes;
        await db.SaveChangesAsync(ct);
        return await SettingsAsync(userId, householdId, ct);
    }

    /// <summary>Sends to every device of the user; devices the push service says are gone are deleted. Returns how many got it.</summary>
    public async Task<int> SendAsync(long userId, object payload, int ttlSeconds, bool urgent, CancellationToken ct)
    {
        var devices = await db.PushSubscriptions.Where(s => s.UserId == userId).ToListAsync(ct);
        var sent = 0;
        foreach (var d in devices)
        {
            switch (await sender.SendAsync(d.Endpoint, d.P256dh, d.Auth, payload, ttlSeconds, urgent, ct))
            {
                case PushResult.Sent: sent++; d.LastSentAtUtc = DateTime.UtcNow; break;
                case PushResult.Gone:
                    db.PushSubscriptions.Remove(d);
                    log.LogInformation("Push subscription gone, removed: UserId={UserId} Id={Id}", userId, d.PushSubscriptionId);
                    break;
            }
        }
        await db.SaveChangesAsync(ct);
        return sent;
    }

    private async Task<HouseholdMembership> Membership(long userId, long householdId, CancellationToken ct) =>
        await db.HouseholdMemberships.SingleOrDefaultAsync(m => m.UserId == userId && m.HouseholdId == householdId, ct)
        ?? throw new ApiException(403, "Not in this household.");
}
