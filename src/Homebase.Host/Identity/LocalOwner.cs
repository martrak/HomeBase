using System.Security.Claims;
using Homebase.Data;
using Homebase.Data.Entities;
using Homebase.Data.Shared;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Host.Identity;

/// <summary>
/// Until Google/Apple sign-in exists (M5), local mode has one user and one household, created on first start.
/// Removed with sign-in.
/// </summary>
public sealed class LocalOwner
{
    public const string UserName = "Local owner";
    public const string HouseholdName = "Home";

    public long UserId { get; private set; }
    public long HouseholdId { get; private set; }
    public bool Ready => UserId != 0 && HouseholdId != 0;

    public async Task EnsureAsync(HomebaseDbContext db, string timeZone)
    {
        var user = await db.Users.OrderBy(u => u.UserId).FirstOrDefaultAsync(u => u.DisplayName == UserName);
        if (user is null)
        {
            user = new User { DisplayName = UserName };
            db.Users.Add(user);
        }
        var household = await db.Households.OrderBy(h => h.HouseholdId).FirstOrDefaultAsync();
        if (household is null)
        {
            household = new Household { Name = HouseholdName, TimeZone = timeZone };
            db.Households.Add(household);
        }
        await db.SaveChangesAsync();
        UserId = user.UserId;
        HouseholdId = household.HouseholdId;
    }
}

/// <summary>
/// The current user for one scope (a request or a job), set once by whoever starts the work: the request
/// middleware (the local owner now, the signed-in user's token from M5), the expiry sweep (the system, per
/// household), or the assistant worker (the user whose turn it is).
/// </summary>
public sealed class ScopedCurrentUser : ICurrentUserService
{
    public long? UserId { get; private set; }
    public long? HouseholdId { get; private set; }
    public bool IsAuthenticated => UserId is not null;
    public ClaimsPrincipal? Principal { get; private set; }

    public void Set(long? userId, long? householdId, ClaimsPrincipal? principal = null)
    {
        UserId = userId;
        HouseholdId = householdId;
        Principal = principal;
    }
}
