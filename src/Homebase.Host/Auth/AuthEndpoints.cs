using System.Net;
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
    /// <summary>Paths that don't need an access token.</summary>
    public static bool IsPublic(PathString path) =>
        path.StartsWithSegments("/api/auth") || path.StartsWithSegments("/api/invites") || path.StartsWithSegments("/api/local/files");

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/auth/config", (ExternalSignIn external, IHostEnvironment env, IConfiguration config, HttpContext ctx) => Results.Json(new
        {
            google = external.Configured(Providers.Google),
            apple = external.Configured(Providers.Apple),
            dev = DevSignInAllowed(env, ctx),
            environment = EnvironmentLabel(env, config),
        }, Json.Web));

        app.MapGet("/api/auth/{provider}/start", (HttpContext ctx, string provider, string? tz, string? invite, ExternalSignIn external) =>
        {
            if (!Providers.IsKnown(provider)) return Results.NotFound();
            return Results.Redirect(external.Start(ctx, provider, tz, invite));
        });

        // Google returns with a GET; Apple with a form POST (response_mode=form_post).
        app.MapGet("/api/auth/google/callback", (HttpContext ctx, string? code, string? state, CancellationToken ct) =>
            CallbackAsync(ctx, Providers.Google, code, state, null, ct));
        app.MapPost("/api/auth/apple/callback", async (HttpContext ctx, CancellationToken ct) =>
        {
            var form = await ctx.Request.ReadFormAsync(ct);
            return await CallbackAsync(ctx, Providers.Apple, form["code"], form["state"], form["user"], ct);
        }).DisableAntiforgery();

        app.MapPost("/api/auth/refresh", async (HttpContext ctx, RefreshTokens refresh, Accounts accounts, AccessTokens tokens, CancellationToken ct) =>
        {
            var raw = ctx.Request.Cookies[RefreshTokens.CookieName];
            var rotated = string.IsNullOrEmpty(raw) ? null : await refresh.RotateAsync(raw, ctx.Request.Headers.UserAgent.ToString(), ct);
            var signedIn = rotated is { } r ? await accounts.CurrentAsync(r.UserId, ct) : null;
            if (rotated is null || signedIn is null)
            {
                if (rotated is { } dead) await refresh.RevokeAsync(dead.Raw, ct);
                RefreshTokens.ClearCookie(ctx);
                return Results.Json(new { error = "Not signed in." }, Json.Web, statusCode: 401);
            }
            return await IssueAsync(ctx, signedIn, rotated.Value.Raw, tokens, accounts, ct);
        });

        app.MapPost("/api/auth/logout", async (HttpContext ctx, RefreshTokens refresh, CancellationToken ct) =>
        {
            if (ctx.Request.Cookies[RefreshTokens.CookieName] is { Length: > 0 } raw) await refresh.RevokeAsync(raw, ct);
            RefreshTokens.ClearCookie(ctx);
            return Results.NoContent();
        });

        // Development only, and only from this PC: signs in as the seeded local user, for everyday work and tests.
        app.MapPost("/api/auth/dev", async (HttpContext ctx, IHostEnvironment env, LocalOwner owner, Accounts accounts, Homebase.Data.HomebaseDbContext db,
            RefreshTokens refresh, AccessTokens tokens, CancellationToken ct) =>
        {
            if (!DevSignInAllowed(env, ctx)) return Results.NotFound();
            var user = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(db.Users, u => u.UserId == owner.UserId, ct);
            var signedIn = await accounts.JoinAsync(user, null, null, ct);
            var raw = await refresh.IssueAsync(user.UserId, ctx.Request.Headers.UserAgent.ToString(), ct);
            return await IssueAsync(ctx, signedIn, raw, tokens, accounts, ct);
        });

        app.MapGet("/api/invites/{token}", async (string token, Accounts accounts, CancellationToken ct) =>
            await accounts.InviteHouseholdAsync(token, ct) is { } name
                ? Results.Json(new { household = name }, Json.Web)
                : Results.Json(new { error = "This invite link has expired. Ask for a new one." }, Json.Web, statusCode: 410));

        // ---- signed in: this account, its devices, the household's people and invites
        app.MapGet("/api/account", async (ICurrentUserService user, Accounts accounts, CancellationToken ct) =>
            Results.Json(await accounts.MeAsync(user.UserId!.Value, ct), Json.Web));
        app.MapGet("/api/account/sessions", async (HttpContext ctx, ICurrentUserService user, RefreshTokens refresh, CancellationToken ct) =>
            Results.Json(await refresh.SessionsAsync(user.UserId!.Value, AccessTokens.SessionId(user.Principal), ct), Json.Web));
        app.MapDelete("/api/account/sessions/{id:guid}", async (Guid id, ICurrentUserService user, RefreshTokens refresh, CancellationToken ct) =>
            await refresh.RevokeSessionAsync(user.UserId!.Value, id, ct) ? Results.NoContent() : Results.NotFound());

        // "This is me": which calendar member this account is (null clears it). The assistant reads it each turn.
        app.MapPut("/api/account/member", async (HttpContext ctx, ICurrentUserService user, Accounts accounts, CancellationToken ct) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<MemberLink>(Json.Web, ct);
            await accounts.LinkMemberAsync(user.UserId!.Value, user.HouseholdId!.Value, string.IsNullOrWhiteSpace(body?.MemberId) ? null : body.MemberId, ct);
            return Results.NoContent();
        });
        app.MapGet("/api/household/people",async (ICurrentUserService user, Accounts accounts, CancellationToken ct) =>
            Results.Json(await accounts.PeopleAsync(user.HouseholdId!.Value, ct), Json.Web));
        app.MapPost("/api/household/invites", async (ICurrentUserService user, Accounts accounts, AuthOptions options, CancellationToken ct) =>
        {
            var (token, expires) = await accounts.CreateInviteAsync(user.HouseholdId!.Value, RoleOf(user), ct);
            return Results.Json(new { url = $"{options.PublicBaseUrl.TrimEnd('/')}/?invite={token}", expiresAt = expires }, Json.Web);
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
            var signedIn = await services.GetRequiredService<Accounts>().SignInAsync(identity, started.Invite, started.TimeZone, ct);
            var raw = await services.GetRequiredService<RefreshTokens>().IssueAsync(signedIn.UserId, ctx.Request.Headers.UserAgent.ToString(), ct);
            RefreshTokens.SetCookie(ctx, raw, DateTime.UtcNow + services.GetRequiredService<AuthOptions>().RefreshTokenLifetime);
            log.LogInformation("Signed in: UserId={UserId} Provider={Provider} NewHousehold={NewHousehold}", [signedIn.UserId, provider, signedIn.NewHousehold]);
            // Apple's callback is a cross-site POST: a 303 makes the browser come back with a plain GET.
            return Results.Redirect("/", permanent: false, preserveMethod: false);
        }
        catch (Exception ex) when (ex is SignInFailedException or ApiException)
        {
            log.LogWarning("Sign-in failed: Provider={Provider} Reason={Reason}", [provider, ex.Message]);
            return Results.Redirect("/?signin_error=" + Uri.EscapeDataString(ex.Message));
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

/// <summary>The body of PUT /api/account/member.</summary>
public sealed record MemberLink(string? MemberId);
