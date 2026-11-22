using Homebase.Core;
using Homebase.Data.Entities;
using Homebase.Host.Auth;

namespace Homebase.Host.Identity;

/// <summary>
/// Ported from Contactify: works out who the request is for from the access token (checked by the JwtBearer
/// handler before this runs), refuses a missing or disabled account or a membership that's gone, and puts the user
/// and household into the log scope of everything the request logs. Only for <c>/api</c>, so static files don't hit
/// the database; sign-in endpoints are public. Never logs names, emails, tokens or calendar content.
/// </summary>
public sealed class CurrentUserMiddleware(RequestDelegate next, ILogger<CurrentUserMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext ctx, ScopedCurrentUser currentUser, Accounts accounts)
    {
        if (!ctx.Request.Path.StartsWithSegments("/api") || AuthEndpoints.IsPublic(ctx.Request.Path)) { await next(ctx); return; }

        var principal = ctx.User;
        if (principal.Identity?.IsAuthenticated != true || AccessTokens.UserId(principal) is not { } userId || AccessTokens.HouseholdId(principal) is not { } householdId)
        {
            await RefuseAsync(ctx, StatusCodes.Status401Unauthorized, "Not signed in.");
            return;
        }

        var membership = await accounts.MembershipAsync(userId, householdId, ctx.RequestAborted);
        if (membership is null)
        {
            logger.LogWarning("Token for a membership that no longer exists: UserId={UserId} HouseholdId={HouseholdId}", userId, householdId);
            await RefuseAsync(ctx, StatusCodes.Status401Unauthorized, "Not signed in.");
            return;
        }
        if (!membership.Value.Active)
        {
            logger.LogWarning("Disabled user refused: UserId={UserId}", userId);
            await RefuseAsync(ctx, StatusCodes.Status403Forbidden, "This account is disabled.");
            return;
        }
        if (membership.Value.Role == HouseholdRole.Viewer && !ViewerMay(ctx.Request))
        {
            await RefuseAsync(ctx, StatusCodes.Status403Forbidden, "You can look at this household's calendar, but not change it.");
            return;
        }
        currentUser.Set(userId, householdId, principal);

        using (logger.BeginScope(new Dictionary<string, object?>
        {
            ["UserId"] = userId,
            ["HouseholdId"] = householdId,
            ["TraceId"] = ctx.TraceIdentifier,
        }))
        {
            await next(ctx);
        }
    }

    /// <summary>
    /// A viewer reads: any GET, and the free-time search (a POST only for its body). Their own account (devices,
    /// joining another household) is theirs to change. Everything else, the assistant included, changes the household.
    /// </summary>
    public static bool ViewerMay(HttpRequest req) =>
        HttpMethods.IsGet(req.Method) || HttpMethods.IsHead(req.Method) || HttpMethods.IsOptions(req.Method)
        || req.Path.StartsWithSegments("/api/account") || req.Path.StartsWithSegments("/api/free-time");

    private static Task RefuseAsync(HttpContext ctx, int status, string message)
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(new { error = message }, Json.Web);
    }
}
