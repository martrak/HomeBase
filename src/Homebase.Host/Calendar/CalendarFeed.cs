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
/// per household for each kind (<see cref="Link"/>); only its SHA-256 is stored, so the link is shown once, when it's
/// made. Making a new one stops the old one of that kind working; turning off stops them all. The feed is read-only: the same iCalendar as the export, with who's in each event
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

    /// <summary>The links a person can have, each with its own key, so making one leaves the others working.</summary>
    public enum Link { Calendar, Gaps, Widget }

    public static void Map(WebApplication app)
    {
        // Under /api/account, so a viewer (who can't change the household) can still subscribe.
        app.MapGet("/api/account/calendar-feed", async (ICurrentUserService user, HomebaseDbContext db, CancellationToken ct) =>
        {
            var m = await Membership(db, user, ct);
            return Results.Json(Status(m), Json.Web);
        });
        // A new link of one kind (calendar, gaps or widget); an old link of that kind stops working, the others don't.
        app.MapPost("/api/account/calendar-feed", async (string? kind, ICurrentUserService user, HomebaseDbContext db, AuthOptions auth, ILoggerFactory logs, CancellationToken ct) =>
        {
            if (!Enum.TryParse<Link>(kind ?? "calendar", ignoreCase: true, out var link)) throw new Web.ApiException(400, "Unknown kind of link.");
            var m = await Membership(db, user, ct);
            var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var hash = Hash(token);
            switch (link)
            {
                case Link.Calendar: m.CalendarFeedTokenHash = hash; break;
                case Link.Gaps: m.GapsCalendarTokenHash = hash; break;
                case Link.Widget: m.GapsWidgetTokenHash = hash; break;
            }
            await db.SaveChangesAsync(ct);
            logs.CreateLogger(typeof(CalendarFeed)).LogInformation("Calendar feed link made: Kind={Kind} UserId={UserId} HouseholdId={HouseholdId}", link, user.UserId, user.HouseholdId);
            var root = $"{auth.PublicBaseUrl.TrimEnd('/')}{FeedPrefix}";
            var url = link switch
            {
                Link.Calendar => $"{root}/{token}.ics",
                Link.Gaps => $"{root}/problems/{token}.ics",
                _ => $"{root}/gaps/{token}.json",
            };
            return Results.Json(new { status = Status(m), url }, Json.Web);
        });
        // Turns off all of this person's links.
        app.MapPost("/api/account/calendar-feed/remove", async (ICurrentUserService user, HomebaseDbContext db, CancellationToken ct) =>
        {
            var m = await Membership(db, user, ct);
            m.CalendarFeedTokenHash = m.GapsCalendarTokenHash = m.GapsWidgetTokenHash = null;
            await db.SaveChangesAsync(ct);
            return Results.Json(Status(m), Json.Web);
        });

        app.MapGet(FeedPrefix + "/{token}.ics", (string token, HttpContext ctx, HomebaseDbContext db, Accounts accounts, ScopedCurrentUser current, CalendarContext calendar, AuthOptions auth, CancellationToken ct) =>
            Serve(token, Link.Calendar, ctx, db, accounts, current, calendar, store => IcsWriter.Write(store, Refresh, whoInTitle: true, feedOnly: true, appUrl: auth.PublicBaseUrl), ct))
            .RequireRateLimiting(AuthEndpoints.PublicRateLimit);
        // A second calendar of just the open childcare and ride gaps, shown in its own colour.
        app.MapGet(FeedPrefix + "/problems/{token}.ics", (string token, HttpContext ctx, HomebaseDbContext db, Accounts accounts, ScopedCurrentUser current, CalendarContext calendar, CancellationToken ct) =>
            Serve(token, Link.Gaps, ctx, db, accounts, current, calendar, store => IcsWriter.WriteProblems(store, store.Clock.Now, Refresh), ct))
            .RequireRateLimiting(AuthEndpoints.PublicRateLimit);
        // The same gaps as JSON, for the Scriptable home-screen widget (web/public/widgets/care-gaps.js).
        app.MapGet(FeedPrefix + "/gaps/{token}.json", (string token, HttpContext ctx, HomebaseDbContext db, Accounts accounts, ScopedCurrentUser current, CalendarContext calendar, CancellationToken ct) =>
            Serve(token, Link.Widget, ctx, db, accounts, current, calendar, store => System.Text.Json.JsonSerializer.Serialize(IcsWriter.Gaps(store, store.Clock.Now), Json.Web), ct, "application/json"))
            .RequireRateLimiting(AuthEndpoints.PublicRateLimit);
    }

    private static object Status(Data.Entities.HouseholdMembership m) => new
    {
        calendar = m.CalendarFeedTokenHash is not null,
        gaps = m.GapsCalendarTokenHash is not null,
        widget = m.GapsWidgetTokenHash is not null,
    };

    /// <summary>A link's own key opens it; the calendar key opens the gaps calendar and widget too (links made before they had their own).</summary>
    private static async Task<IResult> Serve(string token, Link link, HttpContext ctx, HomebaseDbContext db, Accounts accounts, ScopedCurrentUser current, CalendarContext calendar, Func<CalendarStore, string> write, CancellationToken ct, string contentType = "text/calendar")
    {
        if (token.Length is < 20 or > 100) return Results.NotFound();
        var hash = Hash(token);
        var q = db.HouseholdMemberships.AsNoTracking();
        q = link switch
        {
            Link.Calendar => q.Where(x => x.CalendarFeedTokenHash == hash),
            Link.Gaps => q.Where(x => x.GapsCalendarTokenHash == hash || x.CalendarFeedTokenHash == hash),
            _ => q.Where(x => x.GapsWidgetTokenHash == hash || x.CalendarFeedTokenHash == hash),
        };
        var m = await q.Select(x => new { x.UserId, x.HouseholdId }).FirstOrDefaultAsync(ct);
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
