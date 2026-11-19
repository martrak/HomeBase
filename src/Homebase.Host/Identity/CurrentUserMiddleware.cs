using Homebase.Data;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Host.Identity;

/// <summary>
/// Ported from Contactify: works out who the request is for, refuses a disabled account, and puts the user
/// and household into the log scope of everything the request logs. Only for <c>/api</c>, so static files
/// don't hit the database. Never logs names, emails or calendar content.
/// Until sign-in (M5) every request is the local owner.
/// </summary>
public sealed class CurrentUserMiddleware(RequestDelegate next, ILogger<CurrentUserMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext ctx, ScopedCurrentUser currentUser, LocalOwner owner, HomebaseDbContext db)
    {
        if (!ctx.Request.Path.StartsWithSegments("/api")) { await next(ctx); return; }

        if (owner.Ready) currentUser.Set(owner.UserId, owner.HouseholdId);

        if (currentUser.UserId is { } userId)
        {
            var active = await db.Users.AsNoTracking().Where(u => u.UserId == userId).Select(u => (bool?)u.IsActive).FirstOrDefaultAsync(ctx.RequestAborted);
            if (active is null)
            {
                logger.LogWarning("Signed-in user not found: UserId={UserId}", userId);
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            if (active == false)
            {
                logger.LogWarning("Disabled user refused: UserId={UserId}", userId);
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsJsonAsync(new { error = "This account is disabled." });
                return;
            }
        }

        using (logger.BeginScope(new Dictionary<string, object?>
        {
            ["UserId"] = currentUser.UserId,
            ["HouseholdId"] = currentUser.HouseholdId,
            ["TraceId"] = ctx.TraceIdentifier,
        }))
        {
            await next(ctx);
        }
    }
}
