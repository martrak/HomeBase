using System.Security.Cryptography;
using System.Text;
using Homebase.Core;
using Homebase.Data;
using Homebase.Data.Shared;
using Homebase.Host.Auth;
using Homebase.Host.Identity;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Host.Calendar;

/// <summary>
/// A calendar subscription link for a phone's Calendar app (on an iPhone: Settings → Calendar → Accounts → Add Subscribed
/// Calendar, or tapping the webcal:// link), so its widgets show the household's events.
///
/// The link carries a random key instead of a sign-in, since Calendar apps can't sign in. Each person has at most one
/// per household; only its SHA-256 is stored, so the link is shown once, when it's made. Making a new one or turning
/// it off stops the old one working. The feed is read-only: the same iCalendar as the export, with who's in each event
/// added to its title for the widgets. The same key also serves a second calendar of just the open childcare and ride
/// gaps (<see cref="IcsWriter.WriteProblems"/>), to subscribe to separately and colour red, and the same gaps as JSON
/// for the Scriptable home-screen widget.
/// </summary>
public static class CalendarFeed
{
    /// <summary>The public part: the feed itself. Rate limited per device like sign-in (see AuthEndpoints.IsPublic).</summary>
    public const string FeedPrefix = "/api/feed";

    /// <summary>How often the feed asks to be fetched (iPhone uses its own setting, but some apps honour this).</summary>
    private static readonly TimeSpan Refresh = TimeSpan.FromMinutes(15);

    public static void Map(WebApplication app)
    {
        // Under /api/account, so a viewer (who can't change the household) can still subscribe.
        app.MapGet("/api/account/calendar-feed", async (ICurrentUserService user, HomebaseDbContext db, CancellationToken ct) =>
        {
            var m = await Membership(db, user, ct);
            return Results.Json(new { active = m.CalendarFeedTokenHash is not null }, Json.Web);
        });
        // A new link (any old one stops working).
        app.MapPost("/api/account/calendar-feed", async (ICurrentUserService user, HomebaseDbContext db, AuthOptions auth, ILoggerFactory logs, CancellationToken ct) =>
        {
            var m = await Membership(db, user, ct);
            var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            m.CalendarFeedTokenHash = Hash(token);
            await db.SaveChangesAsync(ct);
            logs.CreateLogger(typeof(CalendarFeed)).LogInformation("Calendar feed link made: UserId={UserId} HouseholdId={HouseholdId}", user.UserId, user.HouseholdId);
            var root = $"{auth.PublicBaseUrl.TrimEnd('/')}{FeedPrefix}";
            return Results.Json(new { active = true, url = $"{root}/{token}.ics", problemsUrl = $"{root}/problems/{token}.ics", gapsUrl = $"{root}/gaps/{token}.json" }, Json.Web);
        });
        app.MapPost("/api/account/calendar-feed/remove", async (ICurrentUserService user, HomebaseDbContext db, CancellationToken ct) =>
        {
            var m = await Membership(db, user, ct);
            m.CalendarFeedTokenHash = null;
            await db.SaveChangesAsync(ct);
            return Results.Json(new { active = false }, Json.Web);
        });

        app.MapGet(FeedPrefix + "/{token}.ics", (string token, HttpContext ctx, HomebaseDbContext db, Accounts accounts, ScopedCurrentUser current, CalendarContext calendar, CancellationToken ct) =>
            Serve(token, ctx, db, accounts, current, calendar, store => IcsWriter.Write(store, Refresh, whoInTitle: true, feedOnly: true), ct))
            .RequireRateLimiting(AuthEndpoints.PublicRateLimit);
        // The same key: a second calendar of just the open childcare and ride gaps, shown in its own colour.
        app.MapGet(FeedPrefix + "/problems/{token}.ics", (string token, HttpContext ctx, HomebaseDbContext db, Accounts accounts, ScopedCurrentUser current, CalendarContext calendar, CancellationToken ct) =>
            Serve(token, ctx, db, accounts, current, calendar, store => IcsWriter.WriteProblems(store, store.Clock.Now, Refresh), ct))
            .RequireRateLimiting(AuthEndpoints.PublicRateLimit);
        // The same gaps as JSON, for the Scriptable home-screen widget (web/public/widgets/care-gaps.js).
        app.MapGet(FeedPrefix + "/gaps/{token}.json", (string token, HttpContext ctx, HomebaseDbContext db, Accounts accounts, ScopedCurrentUser current, CalendarContext calendar, CancellationToken ct) =>
            Serve(token, ctx, db, accounts, current, calendar, store => System.Text.Json.JsonSerializer.Serialize(IcsWriter.Gaps(store, store.Clock.Now), Json.Web), ct, "application/json"))
            .RequireRateLimiting(AuthEndpoints.PublicRateLimit);
    }

    private static async Task<IResult> Serve(string token, HttpContext ctx, HomebaseDbContext db, Accounts accounts, ScopedCurrentUser current, CalendarContext calendar, Func<CalendarStore, string> write, CancellationToken ct, string contentType = "text/calendar")
    {
        if (token.Length is < 20 or > 100) return Results.NotFound();
        var hash = Hash(token);
        var m = await db.HouseholdMemberships.AsNoTracking().Where(x => x.CalendarFeedTokenHash == hash)
            .Select(x => new { x.UserId, x.HouseholdId }).FirstOrDefaultAsync(ct);
        // Same answer for a wrong key and a disabled account, so the link says nothing about either.
        if (m is null || await accounts.MembershipAsync(m.UserId, m.HouseholdId, ct) is not { Active: true }) return Results.NotFound();

        current.Set(m.UserId, m.HouseholdId);
        var store = calendar.Open(write: false);
        ctx.Response.Headers.CacheControl = "private, no-store";
        return Results.Text(write(store), contentType, Encoding.UTF8);
    }

    private static async Task<Data.Entities.HouseholdMembership> Membership(HomebaseDbContext db, ICurrentUserService user, CancellationToken ct) =>
        await db.HouseholdMemberships.SingleOrDefaultAsync(m => m.UserId == user.UserId && m.HouseholdId == user.HouseholdId, ct)
        ?? throw new Web.ApiException(403, "Not in this household.");

    private static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
