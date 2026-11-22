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

/// <summary>One of the households an account is in, for the switcher.</summary>
public sealed record HouseholdChoice(long HouseholdId, string Name, string Role);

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
    /// Then the household: an invite joins its household, as the invite's role (even for someone already in another
    /// household); a user with no household gets a new one, as owner, if <paramref name="signupCode"/> allows it.
    /// </summary>
    public async Task<SignedIn> SignInAsync(ExternalIdentity id, string? invite, string? timeZone, CancellationToken ct, string? signupCode = null)
    {
        var login = await db.UserLogins.SingleOrDefaultAsync(l => l.Provider == id.Provider && l.Subject == id.Subject, ct);
        User? user = login is null ? null : await db.Users.SingleAsync(u => u.UserId == login.UserId, ct);
        if (user is null && id.EmailVerified)
            user = await db.Users.OrderBy(u => u.UserId).FirstOrDefaultAsync(u => u.Email == id.Email && u.EmailVerified, ct);
        // Someone new without an invite would start a household: refused here, before an account is made for them.
        if (user is null && string.IsNullOrEmpty(invite)) RequireSignup(signupCode);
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
        if (!user.IsActive) throw new ApiException(403, "This account is disabled.", "disabled");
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

        return await JoinAsync(user, invite, timeZone, ct, signupCode: signupCode);
    }

    /// <summary>Starting a new household needs the sign-up code (see <see cref="AuthOptions.SignupCode"/>).</summary>
    private void RequireSignup(string? signupCode)
    {
        if (options.SignupAllowed(signupCode)) return;
        throw new ApiException(403, options.SignupCode is null
            ? "New households can't be started here. Ask someone for an invite."
            : "To start a new household, enter the sign-up code.", "signup");
    }

    /// <summary>
    /// Puts a signed-in user in a household: the invite's (joining it if they aren't in it yet), else the one they
    /// asked for, else their first, else a new one of their own (which needs the sign-up code). An invite is for one
    /// person: once someone has joined through it, it's spent.
    /// </summary>
    public async Task<SignedIn> JoinAsync(User user, string? invite, string? timeZone, CancellationToken ct, long? preferredHouseholdId = null, string? signupCode = null)
    {
        if (!string.IsNullOrEmpty(invite))
        {
            var hashes = InviteCodes.Hashes(invite);
            var row = await db.HouseholdInvites.FirstOrDefaultAsync(i => hashes.Contains(i.TokenHash), ct);
            if (row is null || row.RevokedAtUtc is not null || row.ExpiresAtUtc <= Now)
                throw new ApiException(410, "That invite has expired or isn't right. Ask for a new one.", "invite");
            var existing = await db.HouseholdMemberships.SingleOrDefaultAsync(m => m.UserId == user.UserId && m.HouseholdId == row.HouseholdId, ct);
            if (existing is not null) return new SignedIn(user.UserId, existing.HouseholdId, existing.Role, false);
            // Claimed in one statement, so two people using the same invite at once can't both get in.
            var claimed = await db.HouseholdInvites.Where(i => i.HouseholdInviteId == row.HouseholdInviteId && i.TimesUsed == 0)
                .ExecuteUpdateAsync(set => set.SetProperty(i => i.TimesUsed, 1), ct);
            if (claimed == 0) throw new ApiException(410, "That invite has already been used. Ask for a new one.", "invite");
            var joined = new HouseholdMembership { UserId = user.UserId, HouseholdId = row.HouseholdId, Role = row.Role };
            db.HouseholdMemberships.Add(joined);
            // Someone invited only to look isn't one of the family's calendar people.
            if (row.Role != HouseholdRole.Viewer) joined.MemberId = await MatchByFirstNameAsync(user, row.HouseholdId, ct);
            await db.SaveChangesAsync(ct);
            log.LogInformation("Joined by invite: UserId={UserId} HouseholdId={HouseholdId} Role={Role} Linked={Linked}", [user.UserId, row.HouseholdId, row.Role, joined.MemberId is not null]);
            return new SignedIn(user.UserId, joined.HouseholdId, joined.Role, false);
        }
        if (await PickAsync(user.UserId, preferredHouseholdId, ct) is { } membership)
            return new SignedIn(user.UserId, membership.HouseholdId, membership.Role, false);

        RequireSignup(signupCode);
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

    /// <summary>
    /// For a refresh: the household the device asked for if the user is still in it, else their first, and the role
    /// there now (memberships can change between refreshes).
    /// </summary>
    public async Task<SignedIn?> CurrentAsync(long userId, CancellationToken ct, long? preferredHouseholdId = null)
    {
        if (!await db.Users.AnyAsync(u => u.UserId == userId && u.IsActive, ct)) return null;
        return await PickAsync(userId, preferredHouseholdId, ct) is { } m ? new SignedIn(userId, m.HouseholdId, m.Role, false) : null;
    }

    private async Task<HouseholdMembership?> PickAsync(long userId, long? preferredHouseholdId, CancellationToken ct) =>
        (preferredHouseholdId is { } want
            ? await db.HouseholdMemberships.AsNoTracking().SingleOrDefaultAsync(m => m.UserId == userId && m.HouseholdId == want, ct)
            : null)
        ?? await db.HouseholdMemberships.AsNoTracking().Where(m => m.UserId == userId).OrderBy(m => m.HouseholdMembershipId).FirstOrDefaultAsync(ct);

    /// <summary>For the household switcher: every household this account is in, oldest membership first.</summary>
    public async Task<List<HouseholdChoice>> HouseholdsAsync(long userId, CancellationToken ct) =>
        (await db.HouseholdMemberships.AsNoTracking().Where(m => m.UserId == userId)
            .Join(db.Households, m => m.HouseholdId, h => h.HouseholdId, (m, h) => new { m.HouseholdMembershipId, h.HouseholdId, h.Name, m.Role })
            .OrderBy(x => x.HouseholdMembershipId).ToListAsync(ct))
        .Select(x => new HouseholdChoice(x.HouseholdId, x.Name, x.Role.ToString().ToLowerInvariant())).ToList();

    /// <summary>
    /// Leaves a household. Not the owner (the household would have no one to run it), and not someone's only
    /// household (there'd be nothing to open). Returns the household to go to next. The token for the one left
    /// stops working at once: the middleware checks the membership on every request.
    /// </summary>
    public async Task<long> LeaveAsync(long userId, long householdId, CancellationToken ct)
    {
        var memberships = await db.HouseholdMemberships.Where(m => m.UserId == userId).OrderBy(m => m.HouseholdMembershipId).ToListAsync(ct);
        var leaving = memberships.SingleOrDefault(m => m.HouseholdId == householdId) ?? throw new ApiException(404, "You aren't in that household.");
        if (leaving.Role == HouseholdRole.Owner) throw new ApiException(409, "The owner can't leave their household.");
        var next = memberships.FirstOrDefault(m => m.HouseholdId != householdId) ?? throw new ApiException(409, "This is your only household, so there's nowhere to go. Join another one first.");
        db.HouseholdMemberships.Remove(leaving);
        await db.SaveChangesAsync(ct);
        log.LogInformation("Left household: UserId={UserId} HouseholdId={HouseholdId}", [userId, householdId]);
        return next.HouseholdId;
    }

    /// <summary>A signed-in user typed an invite code: joins that household (or finds it, if they're already in it).</summary>
    public async Task<SignedIn> JoinByCodeAsync(long userId, string? code, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new ApiException(400, "Type the invite code.");
        var user = await db.Users.SingleAsync(u => u.UserId == userId, ct);
        return await JoinAsync(user, code.Trim(), null, ct);
    }

    // ------------------------------------------------------------------ invites and people

    /// <summary>
    /// A new invite for the household (owners only), for an adult or for someone who can only look. Returns its
    /// code (<c>K7QM4-XPA2B</c>), which is also the link's token.
    /// </summary>
    public async Task<(string Token, DateTime ExpiresAtUtc)> CreateInviteAsync(long householdId, HouseholdRole role, CancellationToken ct, HouseholdRole invites = HouseholdRole.Adult)
    {
        if (role != HouseholdRole.Owner) throw new ApiException(403, "Only the household's owner can invite people.");
        if (invites is not (HouseholdRole.Adult or HouseholdRole.Viewer)) throw new ApiException(400, "An invite is for an adult or a viewer.");
        var raw = InviteCodes.New();
        var row = new HouseholdInvite { HouseholdId = householdId, TokenHash = Secrets.Hash(InviteCodes.Normalize(raw)!), ExpiresAtUtc = Now + options.InviteLifetime, Role = invites };
        db.HouseholdInvites.Add(row);
        await db.SaveChangesAsync(ct);
        return (raw, row.ExpiresAtUtc);
    }

    public async Task<int> RevokeInvitesAsync(long householdId, HouseholdRole role, CancellationToken ct)
    {
        if (role != HouseholdRole.Owner) throw new ApiException(403, "Only the household's owner can change invites.");
        return await db.HouseholdInvites.Where(i => i.HouseholdId == householdId && i.RevokedAtUtc == null && i.ExpiresAtUtc > Now && i.TimesUsed == 0)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.RevokedAtUtc, Now), ct);
    }

    /// <summary>For the sign-in screen: the household an invite joins and as what, or null if it's no good.</summary>
    public async Task<(string Household, HouseholdRole Role)?> InviteHouseholdAsync(string invite, CancellationToken ct)
    {
        var hashes = InviteCodes.Hashes(invite);
        var row = await db.HouseholdInvites.AsNoTracking().FirstOrDefaultAsync(i => hashes.Contains(i.TokenHash), ct);
        if (row is null || row.RevokedAtUtc is not null || row.ExpiresAtUtc <= Now || row.TimesUsed > 0) return null;
        return (await db.Households.Where(h => h.HouseholdId == row.HouseholdId).Select(h => h.Name).SingleAsync(ct), row.Role);
    }

    public async Task<object> PeopleAsync(long householdId, CancellationToken ct)
    {
        var people = await db.HouseholdMemberships.AsNoTracking().Where(m => m.HouseholdId == householdId)
            .Join(db.Users, m => m.UserId, u => u.UserId, (m, u) => new { userId = u.UserId, name = u.DisplayName, role = m.Role.ToString().ToLowerInvariant(), lastSignIn = u.LastLoginAtUtc, memberId = m.MemberId })
            .OrderBy(p => p.userId).ToListAsync(ct);
        var invites = await db.HouseholdInvites.AsNoTracking().CountAsync(i => i.HouseholdId == householdId && i.RevokedAtUtc == null && i.ExpiresAtUtc > Now && i.TimesUsed == 0, ct);
        return new { people, activeInvites = invites };
    }

    /// <summary>
    /// The owner takes someone out of the household. Their token stops working at once (the middleware checks the
    /// membership on every request, and the realtime stream on every heartbeat), and any assistant reply they have
    /// running here is stopped. Not the owner themselves.
    /// </summary>
    public async Task RemoveMemberAsync(long householdId, HouseholdRole actorRole, long actorUserId, long userId, CancellationToken ct)
    {
        var membership = await OthersMembershipAsync(householdId, actorRole, actorUserId, userId, ct);
        db.HouseholdMemberships.Remove(membership);
        await db.SaveChangesAsync(ct);
        await db.AssistantTurns.Where(t => t.HouseholdId == householdId && t.UserId == userId && (t.Status == TurnStatus.Queued || t.Status == TurnStatus.Running))
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.CancelRequested, true), ct);
        log.LogInformation("Removed from household: UserId={UserId} HouseholdId={HouseholdId}", [userId, householdId]);
    }

    /// <summary>The owner makes someone an adult or view-only. Someone made view-only stops being a calendar person.</summary>
    public async Task SetRoleAsync(long householdId, HouseholdRole actorRole, long actorUserId, long userId, HouseholdRole role, CancellationToken ct)
    {
        if (role is not (HouseholdRole.Adult or HouseholdRole.Viewer)) throw new ApiException(400, "Someone can be an adult or view only.");
        var membership = await OthersMembershipAsync(householdId, actorRole, actorUserId, userId, ct);
        membership.Role = role;
        if (role == HouseholdRole.Viewer) membership.MemberId = null;
        await db.SaveChangesAsync(ct);
        log.LogInformation("Role changed: UserId={UserId} HouseholdId={HouseholdId} Role={Role}", [userId, householdId, role]);
    }

    private async Task<HouseholdMembership> OthersMembershipAsync(long householdId, HouseholdRole actorRole, long actorUserId, long userId, CancellationToken ct)
    {
        if (actorRole != HouseholdRole.Owner) throw new ApiException(403, "Only the household's owner can change who's in it.");
        if (userId == actorUserId) throw new ApiException(409, "That's you: the owner stays in their household.");
        var membership = await db.HouseholdMemberships.SingleOrDefaultAsync(m => m.HouseholdId == householdId && m.UserId == userId, ct)
            ?? throw new ApiException(404, "That person isn't in this household.");
        if (membership.Role == HouseholdRole.Owner) throw new ApiException(409, "The owner stays in their household.");
        return membership;
    }

    public async Task<object> MeAsync(long userId, CancellationToken ct) =>
        await db.Users.AsNoTracking().Where(u => u.UserId == userId)
            .Select(u => new { userId = u.UserId, name = u.DisplayName, email = u.Email }).SingleAsync(ct);
}
