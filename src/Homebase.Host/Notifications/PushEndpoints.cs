using Homebase.Core;
using Homebase.Data.Shared;

namespace Homebase.Host.Notifications;

/// <summary>The signed-in person's notifications: settings, this device on or off, and a test.</summary>
public static class PushEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/push", async (ICurrentUserService user, PushService push, CancellationToken ct) =>
            Results.Json(await push.SettingsAsync(user.UserId!.Value, user.HouseholdId!.Value, ct), Json.Web));
        app.MapPost("/api/push/subscriptions", async (HttpContext ctx, ICurrentUserService user, PushService push, CancellationToken ct) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<PushSubscribeRequest>(Json.Web, ct) ?? new(null, null, null);
            return Results.Json(await push.SubscribeAsync(user.UserId!.Value, user.HouseholdId!.Value, body, ctx.Request.Headers.UserAgent.ToString(), ct), Json.Web);
        });
        // A body on DELETE isn't reliable through proxies, so turning a device off is a POST.
        app.MapPost("/api/push/subscriptions/remove", async (HttpContext ctx, ICurrentUserService user, PushService push, CancellationToken ct) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<PushSubscribeRequest>(Json.Web, ct);
            await push.UnsubscribeAsync(user.UserId!.Value, body?.Endpoint, ct);
            return Results.NoContent();
        });
        app.MapPut("/api/push/prefs", async (HttpContext ctx, ICurrentUserService user, PushService push, CancellationToken ct) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<PushPrefsRequest>(Json.Web, ct) ?? new(null, null);
            return Results.Json(await push.SavePrefsAsync(user.UserId!.Value, user.HouseholdId!.Value, body, ct), Json.Web);
        });
        app.MapPost("/api/push/test", async (ICurrentUserService user, PushService push, CancellationToken ct) =>
        {
            var sent = await push.SendAsync(user.UserId!.Value, new { title = "Homebase", body = "Notifications are working on this device.", tag = "test", url = "/" }, 300, false, ct);
            return Results.Json(new { sent }, Json.Web);
        });
    }
}
