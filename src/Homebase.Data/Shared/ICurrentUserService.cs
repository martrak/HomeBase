using System.Security.Claims;

namespace Homebase.Data.Shared;

/// <summary>Who the current request or job is acting for. Ported from Contactify, plus the household.</summary>
public interface ICurrentUserService
{
    /// <summary>Null means the system: a scheduled job or the importer.</summary>
    long? UserId { get; }
    /// <summary>The household being read or written. Null only before a household is chosen.</summary>
    long? HouseholdId { get; }
    bool IsAuthenticated { get; }
    ClaimsPrincipal? Principal { get; }
}

/// <summary>For work with no signed-in user (the expiry sweep, the importer): the caller sets the household
/// for each one it processes. The counterpart of Contactify's <c>SqsCurrentUserService</c>.</summary>
public sealed class SystemCurrentUserService : ICurrentUserService
{
    public long? UserId { get; private set; }
    public long? HouseholdId { get; private set; }
    public bool IsAuthenticated => false;
    public ClaimsPrincipal? Principal => null;

    public void Set(long? userId, long? householdId)
    {
        UserId = userId;
        HouseholdId = householdId;
    }
}
