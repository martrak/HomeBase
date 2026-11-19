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

public sealed class LocalOwnerCurrentUserService(LocalOwner owner) : ICurrentUserService
{
    public long? UserId => owner.Ready ? owner.UserId : null;
    public long? HouseholdId => owner.Ready ? owner.HouseholdId : null;
    public bool IsAuthenticated => owner.Ready;
    public ClaimsPrincipal? Principal => null;
}
