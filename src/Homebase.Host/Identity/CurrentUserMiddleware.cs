using Homebase.Core;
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

    private static Task RefuseAsync(HttpContext ctx, int status, string message)
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(new { error = message }, Json.Web);
    }
}
