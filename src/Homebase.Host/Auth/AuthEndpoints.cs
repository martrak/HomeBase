using System.Net;
using System.Threading.RateLimiting;
using Homebase.Core;
using Homebase.Data.Entities;
using Homebase.Data.Shared;
using Homebase.Host.Identity;
using Homebase.Host.Logging;
using Homebase.Host.Web;
using Microsoft.AspNetCore.Mvc;

namespace Homebase.Host.Auth;

/// <summary>
/// Sign-in endpoints. Public (no access token): <c>/api/auth/*</c> and the invite lookup. A sign-in always ends
/// the same way: a refresh-token cookie for this device, then the page asks <c>/api/auth/refresh</c> for an
/// access token, which it keeps in memory.
/// </summary>
public static class AuthEndpoints
{
    /// <summary>The rate limit on endpoints anyone can call: sign-in, the invite lookup and joining by code.</summary>
    public const string PublicRateLimit = "public";

    /// <summary><see cref="AuthOptions.PublicRequestsPerMinute"/> per device, a fixed one-minute window; then 429.</summary>
    public static IServiceCollection AddPublicRateLimit(this IServiceCollection services, AuthOptions options) =>
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = (rejected, ct) => new ValueTask(rejected.HttpContext.Response.WriteAsJsonAsync(
                new { error = "Too many tries. Wait a minute and try again." }, Json.Web, ct));
            o.AddPolicy(PublicRateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(ClientAddress(ctx), _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = options.PublicRequestsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));
        });

    /// <summary>
    /// The device a request came from. Behind <c>tailscale serve</c> (and Docker's port forwarding) every request
    /// reaches Kestrel from the same local address, and the proxy appends the device's address to
    /// <c>X-Forwarded-For</c>, so its last entry is the device. A request straight to the host (only possible from
    /// this PC: it listens on loopback) counts as its own address.
    /// </summary>
    public static string ClientAddress(HttpContext ctx)
    {
        var forwarded = ctx.Request.Headers["X-Forwarded-For"].ToString();
        if (forwarded.Split(',')[^1].Trim() is { Length: > 0 } last) return last;
        return ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }

    /// <summary>Paths that don't need an access token.</summary>
    public static bool IsPublic(PathString path) =>
        path.StartsWithSegments("/api/auth") || path.StartsWithSegments("/api/invites") || path.StartsWithSegments("/api/local/files")
        // A phone's Calendar app can't sign in: the feed's link carries its own key (Calendar/CalendarFeed.cs).
        || path.StartsWithSegments(Calendar.CalendarFeed.FeedPrefix);

    public static void Map(WebApplication app)
    {
        // Public endpoints are rate limited per device (see AddPublicRateLimit); the API behind a token isn't.
        var auth = app.MapGroup("/api/auth").RequireRateLimiting(PublicRateLimit);

        // The cloud's warm ping (every 15 minutes, infra/): a cheap query, so the database connection, EF Core's model
        // and the query pipeline are ready for the next real request. Reveals nothing.
        auth.MapGet("/warm", async (Homebase.Data.HomebaseDbContext db, CancellationToken ct) =>
        {
            await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AnyAsync(db.Users, ct);
            return Results.NoContent();
        });

        auth.MapGet("/config", (ExternalSignIn external, IHostEnvironment env, IConfiguration config, AuthOptions options, HttpContext ctx) => Results.Json(new
        {
            google = external.Configured(Providers.Google),
            apple = external.Configured(Providers.Apple),
            dev = DevSignInAllowed(env, ctx),
            environment = EnvironmentLabel(env, config),
            // "open" (Development), "code" (starting a household needs the sign-up code) or "closed" (invites only).
            signup = options.SignupMode,
            // Where the page subscribes to realtime channels: AppSync Events in the cloud, /api/realtime locally.
            realtime = ctx.RequestServices.GetService<Cloud.CloudSettings>() is { AppSyncHttpDomain: { } http, AppSyncRealtimeDomain: { } ws }
                ? new { kind = "appsync", httpDomain = http, realtimeDomain = ws }
                : (object)new { kind = "local" },
        }, Json.Web));

        // A POST (not a link), so the sign-up code travels in the body, never in an address bar or history. Answers
        // with the provider's page to send the browser to; the state cookie is set on the way.
        auth.MapPost("/{provider}/start", async (HttpContext ctx, string provider, ExternalSignIn external, AuthOptions options, CancellationToken ct) =>
        {
            if (!Providers.IsKnown(provider)) return Results.NotFound();
            var body = ctx.Request.HasJsonContentType() ? await ctx.Request.ReadFromJsonAsync<StartSignIn>(Json.Web, ct) : null;
            var signup = string.IsNullOrWhiteSpace(body?.Signup) ? null : body.Signup.Trim();
            if (signup is not null && !options.SignupAllowed(signup)) throw new ApiException(403, "That sign-up code isn't right.", "signup");
            return Results.Json(new { url = external.Start(ctx, provider, body?.Tz, body?.Invite, signup) }, Json.Web);
        });

        // Google returns with a GET; Apple with a form POST (response_mode=form_post).
        auth.MapGet("/google/callback", (HttpContext ctx, string? code, string? state, CancellationToken ct) =>
            CallbackAsync(ctx, Providers.Google, code, state, null, ct));
        auth.MapPost("/apple/callback", async (HttpContext ctx, CancellationToken ct) =>
        {
            var form = await ctx.Request.ReadFormAsync(ct);
            return await CallbackAsync(ctx, Providers.Apple, form["code"], form["state"], form["user"], ct);
        }).DisableAntiforgery();

        // ?household= is the household this device has chosen (the switcher); without it, or if the account has
        // left it, the account's first household.
        auth.MapPost("/refresh", async (HttpContext ctx, long? household, RefreshTokens refresh, Accounts accounts, AccessTokens tokens, CancellationToken ct) =>
        {
            var raw = ctx.Request.Cookies[RefreshTokens.CookieName];
            (long UserId, Guid SessionId, string Raw)? rotated;
            try { rotated = string.IsNullOrEmpty(raw) ? null : await refresh.RotateAsync(raw, ctx.Request.Headers.UserAgent.ToString(), ct); }
            catch (RefreshRaceException)
            {
                // Another tab swapped this cookie a moment ago. Its answer holds the new cookie: leave it alone, and
                // the page asks again.
                return Results.Json(new { error = "Signing in again; try once more.", retry = true }, Json.Web, statusCode: 409);
            }
            var signedIn = rotated is { } r ? await accounts.CurrentAsync(r.UserId, ct, household) : null;
            if (rotated is null || signedIn is null)
            {
                if (rotated is { } dead) await refresh.RevokeAsync(dead.Raw, ct);
                RefreshTokens.ClearCookie(ctx);
                return Results.Json(new { error = "Not signed in." }, Json.Web, statusCode: 401);
            }
            return await IssueAsync(ctx, signedIn, rotated.Value.Raw, tokens, accounts, ct);
        });

        auth.MapPost("/logout", async (HttpContext ctx, RefreshTokens refresh, CancellationToken ct) =>
        {
            if (ctx.Request.Cookies[RefreshTokens.CookieName] is { Length: > 0 } raw) await refresh.RevokeAsync(raw, ct);
            RefreshTokens.ClearCookie(ctx);
            return Results.NoContent();
        });

        // Development only, and only from this PC: signs in as the seeded local user, for everyday work and tests.
        auth.MapPost("/dev", async (HttpContext ctx, long? household, IHostEnvironment env, LocalOwner owner, Accounts accounts, Homebase.Data.HomebaseDbContext db,
            RefreshTokens refresh, AccessTokens tokens, CancellationToken ct) =>
        {
            if (!DevSignInAllowed(env, ctx)) return Results.NotFound();
            var user = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(db.Users, u => u.UserId == owner.UserId, ct);
            var signedIn = await accounts.JoinAsync(user, null, null, ct, household);
            var raw = await refresh.IssueAsync(user.UserId, ctx.Request.Headers.UserAgent.ToString(), ct);
            return await IssueAsync(ctx, signedIn, raw, tokens, accounts, ct);
        });

        app.MapGet("/api/invites/{token}", async (string token, Accounts accounts, CancellationToken ct) =>
            await accounts.InviteHouseholdAsync(token, ct) is { } found
                ? Results.Json(new { household = found.Household, role = found.Role.ToString().ToLowerInvariant() }, Json.Web)
                : Results.Json(new { error = "That invite has expired or isn't right. Ask for a new one." }, Json.Web, statusCode: 410))
            .RequireRateLimiting(PublicRateLimit);

        // ---- signed in: this account, its devices, the household's people and invites
        app.MapGet("/api/account", async (ICurrentUserService user, Accounts accounts, CancellationToken ct) =>
            Results.Json(await accounts.MeAsync(user.UserId!.Value, ct), Json.Web));
        app.MapGet("/api/account/sessions", async (HttpContext ctx, ICurrentUserService user, RefreshTokens refresh, CancellationToken ct) =>
            Results.Json(await refresh.SessionsAsync(user.UserId!.Value, AccessTokens.SessionId(user.Principal), ct), Json.Web));
        app.MapDelete("/api/account/sessions/{id:guid}", async (Guid id, ICurrentUserService user, RefreshTokens refresh, CancellationToken ct) =>
            await refresh.RevokeSessionAsync(user.UserId!.Value, id, ct) ? Results.NoContent() : Results.NotFound());

        // The households this account is in (the switcher), and joining another one with an invite code. The page
        // then refreshes with ?household= to get a token for it.
        app.MapGet("/api/account/households", async (ICurrentUserService user, Accounts accounts, CancellationToken ct) =>
            Results.Json(await accounts.HouseholdsAsync(user.UserId!.Value, ct), Json.Web));
        app.MapPost("/api/account/households/join", async (HttpContext ctx, ICurrentUserService user, Accounts accounts, CancellationToken ct) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<JoinCode>(Json.Web, ct);
            var joined = await accounts.JoinByCodeAsync(user.UserId!.Value, body?.Code, ct);
            return Results.Json(new { householdId = joined.HouseholdId, role = joined.Role.ToString().ToLowerInvariant() }, Json.Web);
        }).RequireRateLimiting(PublicRateLimit);

        // Leaving the household this token is for; the page then switches to the one returned.
        app.MapDelete("/api/account/households/current", async (ICurrentUserService user, Accounts accounts, CancellationToken ct) =>
            Results.Json(new { householdId = await accounts.LeaveAsync(user.UserId!.Value, user.HouseholdId!.Value, ct) }, Json.Web));

        // "This is me": which calendar member this account is (null clears it). The assistant reads it each turn.
        app.MapPut("/api/account/member", async (HttpContext ctx, ICurrentUserService user, Accounts accounts, CancellationToken ct) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<MemberLink>(Json.Web, ct);
            await accounts.LinkMemberAsync(user.UserId!.Value, user.HouseholdId!.Value, string.IsNullOrWhiteSpace(body?.MemberId) ? null : body.MemberId, ct);
            return Results.NoContent();
        });
        app.MapGet("/api/household/people",async (ICurrentUserService user, Accounts accounts, CancellationToken ct) =>
            Results.Json(await accounts.PeopleAsync(user.HouseholdId!.Value, ct), Json.Web));
        // The owner takes someone out of the household, or makes them an adult or view-only (body { role }).
        app.MapDelete("/api/household/people/{userId:long}", async (long userId, ICurrentUserService user, Accounts accounts, CancellationToken ct) =>
        {
            await accounts.RemoveMemberAsync(user.HouseholdId!.Value, RoleOf(user), user.UserId!.Value, userId, ct);
            return Results.NoContent();
        });
        app.MapPut("/api/household/people/{userId:long}/role", async (HttpContext ctx, long userId, ICurrentUserService user, Accounts accounts, CancellationToken ct) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<NewInvite>(Json.Web, ct);
            var role = body?.Role?.ToLowerInvariant() switch
            {
                "adult" => HouseholdRole.Adult,
                "viewer" => HouseholdRole.Viewer,
                _ => throw new ApiException(400, "Someone can be an adult or view only."),
            };
            await accounts.SetRoleAsync(user.HouseholdId!.Value, RoleOf(user), user.UserId!.Value, userId, role, ct);
            return Results.NoContent();
        });
        // Body { role: "adult" | "viewer" }; no body is an adult.
        app.MapPost("/api/household/invites", async (HttpContext ctx, ICurrentUserService user, Accounts accounts, AuthOptions options, CancellationToken ct) =>
        {
            var body = ctx.Request.ContentLength > 0 ? await ctx.Request.ReadFromJsonAsync<NewInvite>(Json.Web, ct) : null;
            var invites = body?.Role?.ToLowerInvariant() switch
            {
                null or "" or "adult" => HouseholdRole.Adult,
                "viewer" => HouseholdRole.Viewer,
                _ => throw new ApiException(400, "An invite is for an adult or a viewer."),
            };
            var (token, expires) = await accounts.CreateInviteAsync(user.HouseholdId!.Value, RoleOf(user), ct, invites);
            return Results.Json(new
            {
                url = $"{options.PublicBaseUrl.TrimEnd('/')}/?invite={token}",
                code = token,
                role = invites.ToString().ToLowerInvariant(),
                expiresAt = expires,
            }, Json.Web);
        });
        app.MapDelete("/api/household/invites", async (ICurrentUserService user, Accounts accounts, CancellationToken ct) =>
            Results.Json(new { revoked = await accounts.RevokeInvitesAsync(user.HouseholdId!.Value, RoleOf(user), ct) }, Json.Web));
    }

    private static HouseholdRole RoleOf(ICurrentUserService user) =>
        user.Principal?.FindFirst(AccessTokens.RoleClaim)?.Value == "owner" ? HouseholdRole.Owner : HouseholdRole.Adult;

    /// <summary>Only in Development, and only for a request made on this PC: not through <c>tailscale serve</c>
    /// (which connects from loopback too, but adds forwarding headers).</summary>
    /// <summary>Which copy of the app this is, for the banner across the top: <c>Homebase:EnvironmentLabel</c>
    /// (the Docker instance sets "Personal"), else "Dev" in Development, else none (the real thing).</summary>
    public static string? EnvironmentLabel(IHostEnvironment env, IConfiguration config) =>
        config["Homebase:EnvironmentLabel"] is { Length: > 0 } label ? label.Trim() : env.IsDevelopment() ? "Dev" : null;

    public static bool DevSignInAllowed(IHostEnvironment env, HttpContext ctx) =>
        env.IsDevelopment()
        && ctx.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip)
        && !ctx.Request.Headers.ContainsKey("X-Forwarded-For")
        && !ctx.Request.Headers.ContainsKey("X-Forwarded-Host")
        && !ctx.Request.Headers.ContainsKey("Forwarded");

    private static async Task<IResult> CallbackAsync(HttpContext ctx, string provider, string? code, string? state, string? appleUser, CancellationToken ct)
    {
        var services = ctx.RequestServices;
        var log = services.GetRequiredService<ICallSiteLogger<ExternalSignIn>>();
        try
        {
            var (identity, started) = await services.GetRequiredService<ExternalSignIn>().CompleteAsync(ctx, provider, code, state, appleUser, ct);
            var signedIn = await services.GetRequiredService<Accounts>().SignInAsync(identity, started.Invite, started.TimeZone, ct, started.Signup);
            var raw = await services.GetRequiredService<RefreshTokens>().IssueAsync(signedIn.UserId, ctx.Request.Headers.UserAgent.ToString(), ct);
            RefreshTokens.SetCookie(ctx, raw, DateTime.UtcNow + services.GetRequiredService<AuthOptions>().RefreshTokenLifetime);
            log.LogInformation("Signed in: UserId={UserId} Provider={Provider} NewHousehold={NewHousehold}", [signedIn.UserId, provider, signedIn.NewHousehold]);
            // Apple's callback is a cross-site POST: a 303 makes the browser come back with a plain GET. After an
            // invite, the page switches to the household it joined.
            var back = started.Invite is { Length: > 0 } ? $"/?household={signedIn.HouseholdId}" : "/";
            return Results.Redirect(back, permanent: false, preserveMethod: false);
        }
        catch (Exception ex) when (ex is SignInFailedException or ApiException)
        {
            // Only a fixed word goes back in the address; the page has its own text for each one, so a link someone
            // crafted can't put words of theirs on the sign-in screen.
            var why = ex switch { SignInFailedException f => f.Code, ApiException { Code: { } c } => c, _ => "failed" };
            log.LogWarning("Sign-in failed: Provider={Provider} Code={Code} Reason={Reason}", [provider, why, ex.Message]);
            return Results.Redirect("/?signin_error=" + Uri.EscapeDataString(why));
        }
    }

    private static async Task<IResult> IssueAsync(HttpContext ctx, SignedIn signedIn, string refreshRaw, AccessTokens tokens, Accounts accounts, CancellationToken ct)
    {
        var options = ctx.RequestServices.GetRequiredService<AuthOptions>();
        RefreshTokens.SetCookie(ctx, refreshRaw, DateTime.UtcNow + options.RefreshTokenLifetime);
        var session = await ctx.RequestServices.GetRequiredService<RefreshTokens>().SessionOfAsync(refreshRaw, ct);
        var (access, expires) = tokens.Create(signedIn.UserId, signedIn.HouseholdId, signedIn.Role, session);
        return Results.Json(new
        {
            accessToken = access,
            expiresAt = expires,
            userId = signedIn.UserId,
            householdId = signedIn.HouseholdId,
            role = signedIn.Role.ToString().ToLowerInvariant(),
            user = await accounts.MeAsync(signedIn.UserId, ct),
        }, Json.Web);
    }
}

/// <summary>The body of POST /api/auth/{provider}/start.</summary>
public sealed record StartSignIn(string? Tz, string? Invite, string? Signup);

/// <summary>The body of PUT /api/account/member.</summary>
public sealed record MemberLink(string? MemberId);

/// <summary>The body of POST /api/account/households/join.</summary>
public sealed record JoinCode(string? Code);

/// <summary>The body of POST /api/household/invites.</summary>
public sealed record NewInvite(string? Role);
