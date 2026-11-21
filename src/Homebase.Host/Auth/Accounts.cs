using Homebase.Core;
using Homebase.Data;
using Homebase.Data.Entities;
using Homebase.Host.Calendar;
using Homebase.Host.Identity;
using Homebase.Host.Logging;
using Homebase.Host.Web;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Host.Auth;

/// <summary>Who a sign-in ended up as.</summary>
public sealed record SignedIn(long UserId, long HouseholdId, HouseholdRole Role, bool NewHousehold);

/// <summary>
/// Accounts and households: finds, links or creates the user for a provider sign-in, joins them to a household
/// (through an invite, or a new one of their own) and manages invite links.
/// </summary>
public sealed class Accounts(HomebaseDbContext db, IServiceScopeFactory scopes, AuthOptions options, TimeProvider clock, ICallSiteLogger<Accounts> log)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>
    /// The rules (from Contactify's OAuth plan, without passwords):
    /// <list type="number">
    /// <item>A known (provider, sub) signs in its user.</item>
    /// <item>Otherwise a verified email that matches a user with a verified email links this login to that user.</item>
    /// <item>Otherwise a new user. A stored email is never overwritten later.</item>
    /// </list>
    /// Then the household: an invite joins its household as an adult; a user with no household gets a new one, as owner.
    /// </summary>
    public async Task<SignedIn> SignInAsync(ExternalIdentity id, string? invite, string? timeZone, CancellationToken ct)
    {
        var login = await db.UserLogins.SingleOrDefaultAsync(l => l.Provider == id.Provider && l.Subject == id.Subject, ct);
        User? user = login is null ? null : await db.Users.SingleAsync(u => u.UserId == login.UserId, ct);
        if (user is null && id.EmailVerified)
            user = await db.Users.OrderBy(u => u.UserId).FirstOrDefaultAsync(u => u.Email == id.Email && u.EmailVerified, ct);
        if (user is null)
        {
            user = new User
            {
                DisplayName = id.Name ?? id.Email?.Split('@')[0] ?? "Family member",
                GivenName = Cap(id.GivenName),
                FamilyName = Cap(id.FamilyName),
                Email = id.Email,
                EmailVerified = id.EmailVerified,
            };
            db.Users.Add(user);
            await db.SaveChangesAsync(ct);
            log.LogInformation("New user: UserId={UserId} Provider={Provider}", [user.UserId, id.Provider]);
        }
        if (!user.IsActive) throw new ApiException(403, "This account is disabled.");
        if (login is null)
        {
            login = new UserLogin { UserId = user.UserId, Provider = id.Provider, Subject = id.Subject, Email = id.Email };
            db.UserLogins.Add(login);
        }
        login.LastUsedAtUtc = Now;
        user.LastLoginAtUtc = Now;
        // Apple sends the name only the first time; keep it if the account was created without one.
        if (id.Name is not null && user.DisplayName == (user.Email?.Split('@')[0] ?? "Family member")) user.DisplayName = id.Name;
        // Accounts made before names were kept (or by a provider that skipped them) pick them up once.
        if (user.GivenName is null && user.FamilyName is null)
        {
            user.GivenName = Cap(id.GivenName);
            user.FamilyName = Cap(id.FamilyName);
        }
        await db.SaveChangesAsync(ct);

        return await JoinAsync(user, invite, timeZone, ct);
    }

    /// <summary>Puts a signed-in user in a household: the invite's, their existing one, or a new one.</summary>
    public async Task<SignedIn> JoinAsync(User user, string? invite, string? timeZone, CancellationToken ct)
    {
        var membership = await db.HouseholdMemberships.Where(m => m.UserId == user.UserId).OrderBy(m => m.HouseholdMembershipId).FirstOrDefaultAsync(ct);
        if (!string.IsNullOrEmpty(invite))
        {
            var row = await db.HouseholdInvites.SingleOrDefaultAsync(i => i.TokenHash == Secrets.Hash(invite), ct);
            if (row is null || row.RevokedAtUtc is not null || row.ExpiresAtUtc <= Now)
                throw new ApiException(410, "This invite link has expired. Ask for a new one.");
            if (membership is not null && membership.HouseholdId != row.HouseholdId)
                throw new ApiException(409, "This account already belongs to another household.");
            if (membership is null)
            {
                membership = new HouseholdMembership { UserId = user.UserId, HouseholdId = row.HouseholdId, Role = HouseholdRole.Adult };
                db.HouseholdMemberships.Add(membership);
                row.TimesUsed++;
                membership.MemberId = await MatchByFirstNameAsync(user, row.HouseholdId, ct);
                await db.SaveChangesAsync(ct);
                log.LogInformation("Joined by invite: UserId={UserId} HouseholdId={HouseholdId} Linked={Linked}", [user.UserId, row.HouseholdId, membership.MemberId is not null]);
            }
            return new SignedIn(user.UserId, membership.HouseholdId, membership.Role, false);
        }
        if (membership is not null) return new SignedIn(user.UserId, membership.HouseholdId, membership.Role, false);

        var zone = ValidZone(timeZone);
        var householdName = user.FamilyName is { } last ? $"{last} family" : "Family";
        var household = new Household { Name = householdName, TimeZone = zone };
        db.Households.Add(household);
        await db.SaveChangesAsync(ct);
        var owned = new HouseholdMembership { UserId = user.UserId, HouseholdId = household.HouseholdId, Role = HouseholdRole.Owner };
        db.HouseholdMemberships.Add(owned);
        await db.SaveChangesAsync(ct);
        owned.MemberId = await InitializeCalendarAsync(user, household.HouseholdId, zone, user.FamilyName is null ? null : householdName, ct);
        await db.SaveChangesAsync(ct);
        log.LogInformation("New household: UserId={UserId} HouseholdId={HouseholdId}", [user.UserId, household.HouseholdId]);
        return new SignedIn(user.UserId, household.HouseholdId, HouseholdRole.Owner, true);
    }

    /// <summary>The browser's IANA zone when the server knows it; otherwise UTC (onboarding shows it to change).</summary>
    public static string ValidZone(string? timeZone) =>
        !string.IsNullOrWhiteSpace(timeZone) && TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out _) ? timeZone : "UTC";

    /// <summary>
    /// A new household's calendar starts with the browser's time zone, the household name from the owner's last name
    /// (when known), and the owner as its first adult, under their first name. Onboarding does the rest.
    /// Returns the owner's member id, for their account's link.
    /// </summary>
    private async Task<string?> InitializeCalendarAsync(User owner, long householdId, string zone, string? householdName, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ScopedCurrentUser>().Set(owner.UserId, householdId);
        var calendar = scope.ServiceProvider.GetRequiredService<CalendarContext>();
        var store = calendar.Open(write: true);
        var settings = Json.Clone(store.Settings);
        settings.TimeZone = zone;
        if (householdName is not null) settings.HouseholdName = householdName;
        store.SaveSettings(settings, Actor.User);
        // The first name, else the first word of a real name; never a name made from the email or the placeholder.
        var madeUp = owner.DisplayName == "Family member" || owner.DisplayName == owner.Email?.Split('@')[0];
        var first = owner.GivenName ?? (madeUp ? null : owner.DisplayName.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault());
        var member = string.IsNullOrWhiteSpace(first) ? null : store.SaveMember(new Member { Name = first, Role = Role.Adult }, Actor.User);
        await calendar.CommitAsync(ct);
        return member?.Id;
    }

    /// <summary>
    /// For someone joining by invite: the one member with their first name that no other account is linked to, if
    /// exactly one. Anything less certain stays unlinked, for them to pick under Settings → Account.
    /// </summary>
    private async Task<string?> MatchByFirstNameAsync(User user, long householdId, CancellationToken ct)
    {
        if (user.GivenName is not { } given) return null;
        var taken = await LinkedMemberIdsAsync(householdId, ct);
        var matches = (await MembersAsync(user.UserId, householdId))
            .Where(m => string.Equals(m.Name, given, StringComparison.OrdinalIgnoreCase) && !taken.Contains(m.Id)).ToList();
        return matches.Count == 1 ? matches[0].Id : null;
    }

    /// <summary>"This is me": links the account to a calendar member, or clears the link (null).</summary>
    public async Task LinkMemberAsync(long userId, long householdId, string? memberId, CancellationToken ct)
    {
        var membership = await db.HouseholdMemberships.SingleAsync(m => m.UserId == userId && m.HouseholdId == householdId, ct);
        if (memberId is not null)
        {
            if (!(await MembersAsync(userId, householdId)).Any(m => m.Id == memberId))
                throw new ApiException(404, "That person isn't in the calendar.");
            if ((await LinkedMemberIdsAsync(householdId, ct, except: userId)).Contains(memberId))
                throw new ApiException(409, "Another account is already linked to that person.");
        }
        membership.MemberId = memberId;
        await db.SaveChangesAsync(ct);
    }

    private async Task<HashSet<string>> LinkedMemberIdsAsync(long householdId, CancellationToken ct, long? except = null) =>
        (await db.HouseholdMemberships.AsNoTracking()
            .Where(m => m.HouseholdId == householdId && m.MemberId != null && m.UserId != except)
            .Select(m => m.MemberId!).ToListAsync(ct)).ToHashSet();

    private async Task<IReadOnlyList<Member>> MembersAsync(long userId, long householdId)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ScopedCurrentUser>().Set(userId, householdId);
        return scope.ServiceProvider.GetRequiredService<CalendarContext>().Open(write: false).Members;
    }

    private static string? Cap(string? s) => s is { Length: > 100 } ? s[..100] : s;

    /// <summary>The membership a token is for, if the user is still active and still in that household.</summary>
    public async Task<(bool Active, HouseholdRole Role)?> MembershipAsync(long userId, long householdId, CancellationToken ct)
    {
        var row = await db.HouseholdMemberships.AsNoTracking()
            .Where(m => m.UserId == userId && m.HouseholdId == householdId)
            .Join(db.Users, m => m.UserId, u => u.UserId, (m, u) => new { u.IsActive, m.Role })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : (row.IsActive, row.Role);
    }

    /// <summary>For a refresh: the user's household and role now (memberships can change between refreshes).</summary>
    public async Task<SignedIn?> CurrentAsync(long userId, CancellationToken ct)
    {
        var row = await db.HouseholdMemberships.AsNoTracking().Where(m => m.UserId == userId)
            .Join(db.Users, m => m.UserId, u => u.UserId, (m, u) => new { m.HouseholdMembershipId, m.HouseholdId, m.Role, u.IsActive })
            .OrderBy(x => x.HouseholdMembershipId).FirstOrDefaultAsync(ct);
        return row is null || !row.IsActive ? null : new SignedIn(userId, row.HouseholdId, row.Role, false);
    }

    // ------------------------------------------------------------------ invites and people

    /// <summary>A new invite link for the household (owners only). Returns the raw token for the link.</summary>
    public async Task<(string Token, DateTime ExpiresAtUtc)> CreateInviteAsync(long householdId, HouseholdRole role, CancellationToken ct)
    {
        if (role != HouseholdRole.Owner) throw new ApiException(403, "Only the household's owner can invite people.");
        var raw = Secrets.NewToken();
        var row = new HouseholdInvite { HouseholdId = householdId, TokenHash = Secrets.Hash(raw), ExpiresAtUtc = Now + options.InviteLifetime };
        db.HouseholdInvites.Add(row);
        await db.SaveChangesAsync(ct);
        return (raw, row.ExpiresAtUtc);
    }

    public async Task<int> RevokeInvitesAsync(long householdId, HouseholdRole role, CancellationToken ct)
    {
        if (role != HouseholdRole.Owner) throw new ApiException(403, "Only the household's owner can change invites.");
        return await db.HouseholdInvites.Where(i => i.HouseholdId == householdId && i.RevokedAtUtc == null && i.ExpiresAtUtc > Now)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.RevokedAtUtc, Now), ct);
    }

    /// <summary>For the sign-in screen: the household an invite link joins, or null if the link is no good.</summary>
    public async Task<string?> InviteHouseholdAsync(string invite, CancellationToken ct)
    {
        var row = await db.HouseholdInvites.AsNoTracking().SingleOrDefaultAsync(i => i.TokenHash == Secrets.Hash(invite), ct);
        if (row is null || row.RevokedAtUtc is not null || row.ExpiresAtUtc <= Now) return null;
        return await db.Households.Where(h => h.HouseholdId == row.HouseholdId).Select(h => h.Name).SingleAsync(ct);
    }

    public async Task<object> PeopleAsync(long householdId, CancellationToken ct)
    {
        var people = await db.HouseholdMemberships.AsNoTracking().Where(m => m.HouseholdId == householdId)
            .Join(db.Users, m => m.UserId, u => u.UserId, (m, u) => new { userId = u.UserId, name = u.DisplayName, role = m.Role.ToString().ToLowerInvariant(), lastSignIn = u.LastLoginAtUtc, memberId = m.MemberId })
            .OrderBy(p => p.userId).ToListAsync(ct);
        var invites = await db.HouseholdInvites.AsNoTracking().CountAsync(i => i.HouseholdId == householdId && i.RevokedAtUtc == null && i.ExpiresAtUtc > Now, ct);
        return new { people, activeInvites = invites };
    }

    public async Task<object> MeAsync(long userId, CancellationToken ct) =>
        await db.Users.AsNoTracking().Where(u => u.UserId == userId)
            .Select(u => new { userId = u.UserId, name = u.DisplayName, email = u.Email }).SingleAsync(ct);
}
