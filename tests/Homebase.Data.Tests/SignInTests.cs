using Homebase.Data.Entities;
using Homebase.Host.Auth;
using Homebase.Host.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Homebase.Data.Tests.PostgresFixture;

namespace Homebase.Data.Tests;

/// <summary>Finding, linking or creating users; households and invites; refresh-token rotation. Real database.</summary>
[Collection(PostgresCollection.Name)]
public sealed class SignInTests(PostgresFixture pg)
{
    private static int _n;
    private static string Sub() => $"sub-{Interlocked.Increment(ref _n)}-{Guid.NewGuid():N}";
    private static string Email() => $"p{Guid.NewGuid():N}@example.com";

    private async Task<SignedIn> SignInAsync(ExternalIdentity id, string? invite = null, string? tz = "America/Chicago")
    {
        await using var scope = pg.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<Accounts>().SignInAsync(id, invite, tz, default);
    }

    private async Task<string> InviteAsync(SignedIn owner)
    {
        await using var scope = pg.As(owner.UserId, owner.HouseholdId);
        return (await scope.ServiceProvider.GetRequiredService<Accounts>().CreateInviteAsync(owner.HouseholdId, owner.Role, default)).Token;
    }

    [Fact]
    public async Task A_first_sign_in_makes_a_household_with_the_browser_time_zone_and_the_next_one_finds_it()
    {
        var id = new ExternalIdentity("google", Sub(), Email(), true, "Pat Smith");
        var first = await SignInAsync(id);
        Assert.True(first.NewHousehold);
        Assert.Equal(HouseholdRole.Owner, first.Role);

        await using (var scope = pg.As(first.UserId, first.HouseholdId))
        {
            var calendar = Calendar(scope);
            calendar.Open(write: false);
            Assert.Equal("America/Chicago", calendar.Store.Settings.TimeZone);
            Assert.False(calendar.Store.Settings.OnboardingDone);
            Assert.Equal("Pat Smith", (await Db(scope).Users.SingleAsync(u => u.UserId == first.UserId)).DisplayName);
        }

        var again = await SignInAsync(id with { Name = "Someone Else" });
        Assert.Equal((first.UserId, first.HouseholdId, false), (again.UserId, again.HouseholdId, again.NewHousehold));
    }

    [Fact]
    public async Task A_new_household_is_named_after_the_owner_and_starts_with_them_as_an_adult()
    {
        var first = await SignInAsync(new ExternalIdentity("google", Sub(), Email(), true, "Pat Smith", "Pat", "Smith"));

        await using var scope = pg.As(first.UserId, first.HouseholdId);
        var user = await Db(scope).Users.SingleAsync(u => u.UserId == first.UserId);
        Assert.Equal(("Pat", "Smith"), (user.GivenName, user.FamilyName));
        Assert.Equal("Smith family", (await Db(scope).Households.SingleAsync(h => h.HouseholdId == first.HouseholdId)).Name);
        var calendar = Calendar(scope);
        calendar.Open(write: false);
        Assert.Equal("Smith family", calendar.Store.Settings.HouseholdName);
        var member = Assert.Single(calendar.Store.Members);
        Assert.Equal(("Pat", Homebase.Core.Role.Adult), (member.Name, member.Role));
        Assert.Equal(member.Id, (await Db(scope).HouseholdMemberships.SingleAsync(m => m.UserId == first.UserId)).MemberId);
    }

    [Fact]
    public async Task An_invited_adult_is_linked_to_the_one_unlinked_member_with_their_first_name()
    {
        var owner = await SignInAsync(new ExternalIdentity("google", Sub(), Email(), true, "Pat Smith", "Pat", "Smith"));
        await using (var scope = pg.As(owner.UserId, owner.HouseholdId))
        {
            var store = Calendar(scope).Open(write: true);
            store.SaveMember(new Homebase.Core.Member { Name = "Sam", Role = Homebase.Core.Role.Adult }, Homebase.Core.Actor.User);
            store.SaveMember(new Homebase.Core.Member { Name = "Mia", Role = Homebase.Core.Role.Child }, Homebase.Core.Actor.User);
            await Calendar(scope).CommitAsync();
        }

        var sam = await SignInAsync(new ExternalIdentity("google", Sub(), Email(), true, "Sam Smith", "sam", "Smith"), await InviteAsync(owner));
        var lee = await SignInAsync(new ExternalIdentity("google", Sub(), Email(), true, "Lee Jones", "Lee", "Jones"), await InviteAsync(owner));

        await using (var scope = pg.As(owner.UserId, owner.HouseholdId))
        {
            var links = await Db(scope).HouseholdMemberships.Where(m => m.HouseholdId == owner.HouseholdId).ToDictionaryAsync(m => m.UserId, m => m.MemberId);
            Assert.Equal("sam", links[sam.UserId]);
            Assert.Null(links[lee.UserId]);
        }
    }

    [Fact]
    public async Task This_is_me_links_a_member_once_per_household_and_can_be_cleared()
    {
        var owner = await SignInAsync(new ExternalIdentity("google", Sub(), Email(), true, "Pat Smith", "Pat", "Smith"));
        var adult = await SignInAsync(new ExternalIdentity("google", Sub(), Email(), true, null), await InviteAsync(owner));

        await using var scope = pg.As(adult.UserId, adult.HouseholdId);
        var accounts = scope.ServiceProvider.GetRequiredService<Accounts>();
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiException>(() => accounts.LinkMemberAsync(adult.UserId, adult.HouseholdId, "pat", default))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<ApiException>(() => accounts.LinkMemberAsync(adult.UserId, adult.HouseholdId, "nobody", default))).Status);

        await accounts.LinkMemberAsync(owner.UserId, owner.HouseholdId, null, default);
        await accounts.LinkMemberAsync(adult.UserId, adult.HouseholdId, "pat", default);
        Assert.Equal("pat", (await Db(scope).HouseholdMemberships.AsNoTracking().SingleAsync(m => m.UserId == adult.UserId)).MemberId);
    }

    [Fact]
    public async Task Without_a_real_name_the_household_starts_empty_and_the_names_fill_in_later()
    {
        var email = Email();
        var sub = Sub();
        var first = await SignInAsync(new ExternalIdentity("google", sub, email, true, null));

        await using (var scope = pg.As(first.UserId, first.HouseholdId))
        {
            var calendar = Calendar(scope);
            calendar.Open(write: false);
            Assert.Empty(calendar.Store.Members);
            Assert.Equal("Our family", calendar.Store.Settings.HouseholdName);
        }

        await SignInAsync(new ExternalIdentity("google", sub, email, true, "Pat Smith", "Pat", "Smith"));
        await using (var scope = pg.As(first.UserId, first.HouseholdId))
        {
            var user = await Db(scope).Users.SingleAsync(u => u.UserId == first.UserId);
            Assert.Equal(("Pat", "Smith"), (user.GivenName, user.FamilyName));
        }
    }

    [Fact]
    public async Task A_second_provider_links_by_verified_email_only()
    {
        var email = Email();
        var google = await SignInAsync(new ExternalIdentity("google", Sub(), email, true, "Pat"));
        var apple = await SignInAsync(new ExternalIdentity("apple", Sub(), email, true, null));
        Assert.Equal(google.UserId, apple.UserId);

        // An unverified email never links: it's a new person with their own household.
        var unverified = await SignInAsync(new ExternalIdentity("apple", Sub(), email, false, null));
        Assert.NotEqual(google.UserId, unverified.UserId);
        Assert.NotEqual(google.HouseholdId, unverified.HouseholdId);
    }

    [Fact]
    public async Task An_invite_joins_the_household_as_an_adult_until_it_expires_or_is_revoked()
    {
        var owner = await SignInAsync(new ExternalIdentity("google", Sub(), Email(), true, "Owner"));
        var invite = await InviteAsync(owner);

        var adult = await SignInAsync(new ExternalIdentity("apple", Sub(), Email(), true, "Partner"), invite);
        Assert.Equal(owner.HouseholdId, adult.HouseholdId);
        Assert.Equal(HouseholdRole.Adult, adult.Role);
        Assert.False(adult.NewHousehold);

        // Adults can't invite.
        await using (var scope = pg.As(adult.UserId, adult.HouseholdId))
            Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => scope.ServiceProvider.GetRequiredService<Accounts>().CreateInviteAsync(adult.HouseholdId, adult.Role, default))).Status);

        // Someone who already has their own household joins this one too, and keeps theirs.
        var other = await SignInAsync(new ExternalIdentity("google", Sub(), Email(), true, "Other"));
        var otherSub = await SubOf(other.UserId);
        var both = await SignInAsync(new ExternalIdentity("google", otherSub, null, false, null), invite);
        Assert.Equal((other.UserId, owner.HouseholdId, HouseholdRole.Adult), (both.UserId, both.HouseholdId, both.Role));
        await using (var scope = pg.Services.CreateAsyncScope())
            Assert.Equal([other.HouseholdId, owner.HouseholdId],
                (await scope.ServiceProvider.GetRequiredService<Accounts>().HouseholdsAsync(other.UserId, default)).Select(h => h.HouseholdId));

        await using (var scope = pg.As(owner.UserId, owner.HouseholdId))
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<Accounts>().RevokeInvitesAsync(owner.HouseholdId, owner.Role, default));
        Assert.Equal(410, (await Assert.ThrowsAsync<ApiException>(() => SignInAsync(new ExternalIdentity("google", Sub(), Email(), true, "Late"), invite))).Status);

        var expiring = await InviteAsync(owner);
        pg.Clock.Now = DateTimeOffset.UtcNow.AddDays(8);
        try
        {
            Assert.Equal(410, (await Assert.ThrowsAsync<ApiException>(() => SignInAsync(new ExternalIdentity("google", Sub(), Email(), true, "Later"), expiring))).Status);
        }
        finally { pg.Clock.Now = null; }
    }

    [Fact]
    public async Task A_typed_code_joins_a_second_household_as_a_viewer_and_refresh_keeps_the_chosen_one()
    {
        var mine = await SignInAsync(new ExternalIdentity("google", Sub(), Email(), true, "Pat Smith", "Pat", "Smith"));
        var theirs = await SignInAsync(new ExternalIdentity("google", Sub(), Email(), true, "Gran Jones", "Gran", "Jones"));
        string code;
        await using (var scope = pg.As(mine.UserId, mine.HouseholdId))
            code = (await scope.ServiceProvider.GetRequiredService<Accounts>().CreateInviteAsync(mine.HouseholdId, mine.Role, default, HouseholdRole.Viewer)).Token;
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{5}-[0-9A-HJKMNP-TV-Z]{5}$", code);

        await using var s = pg.Services.CreateAsyncScope();
        var accounts = s.ServiceProvider.GetRequiredService<Accounts>();
        Assert.Equal(("Smith family", HouseholdRole.Viewer), await accounts.InviteHouseholdAsync(code, default));

        // Typed sloppily: lower case, a space for the dash, O for zero.
        var typed = code.ToLowerInvariant().Replace('-', ' ').Replace('0', 'o');
        var joined = await accounts.JoinByCodeAsync(theirs.UserId, typed, default);
        Assert.Equal((mine.HouseholdId, HouseholdRole.Viewer), (joined.HouseholdId, joined.Role));
        // A viewer isn't matched to a calendar person, and the code again just finds the household.
        Assert.Null((await Db(s).HouseholdMemberships.SingleAsync(m => m.UserId == theirs.UserId && m.HouseholdId == mine.HouseholdId)).MemberId);
        Assert.Equal(mine.HouseholdId, (await accounts.JoinByCodeAsync(theirs.UserId, code, default)).HouseholdId);
        Assert.Equal(410, (await Assert.ThrowsAsync<ApiException>(() => accounts.JoinByCodeAsync(theirs.UserId, "ZZZZZ-ZZZZZ", default))).Status);

        Assert.Equal(theirs.HouseholdId, (await accounts.CurrentAsync(theirs.UserId, default))!.HouseholdId);
        Assert.Equal((mine.HouseholdId, HouseholdRole.Viewer), ((await accounts.CurrentAsync(theirs.UserId, default, mine.HouseholdId))!) is var c ? (c.HouseholdId, c.Role) : default);
        // A household they aren't in falls back to their first.
        Assert.Equal(theirs.HouseholdId, (await accounts.CurrentAsync(theirs.UserId, default, mine.HouseholdId + 100_000))!.HouseholdId);
    }

    [Fact]
    public async Task Leaving_a_household_needs_another_to_go_to_and_never_takes_the_owner()
    {
        var owner = await SignInAsync(new ExternalIdentity("google", Sub(), Email(), true, "Owner"));
        var guest = await SignInAsync(new ExternalIdentity("google", Sub(), Email(), true, "Guest"));
        var joined = await SignInAsync(new ExternalIdentity("google", await SubOf(guest.UserId), null, false, null), await InviteAsync(owner));
        Assert.Equal(owner.HouseholdId, joined.HouseholdId);

        await using var s = pg.Services.CreateAsyncScope();
        var accounts = s.ServiceProvider.GetRequiredService<Accounts>();
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiException>(() => accounts.LeaveAsync(owner.UserId, owner.HouseholdId, default))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<ApiException>(() => accounts.LeaveAsync(owner.UserId, guest.HouseholdId, default))).Status);

        Assert.Equal(guest.HouseholdId, await accounts.LeaveAsync(guest.UserId, owner.HouseholdId, default));
        Assert.Null(await accounts.MembershipAsync(guest.UserId, owner.HouseholdId, default));
        Assert.Equal([guest.HouseholdId], (await accounts.HouseholdsAsync(guest.UserId, default)).Select(h => h.HouseholdId));
    }

    private async Task<string> SubOf(long userId)
    {
        await using var scope = pg.Services.CreateAsyncScope();
        return await Db(scope).UserLogins.Where(l => l.UserId == userId).Select(l => l.Subject).FirstAsync();
    }

    [Fact]
    public async Task Refresh_tokens_rotate_and_a_reused_one_signs_out_every_device()
    {
        var user = await SignInAsync(new ExternalIdentity("google", Sub(), Email(), true, "Pat"));
        await using var scope = pg.Services.CreateAsyncScope();
        var tokens = scope.ServiceProvider.GetRequiredService<RefreshTokens>();

        var phone = await tokens.IssueAsync(user.UserId, "iPhone", default);
        var laptop = await tokens.IssueAsync(user.UserId, "Laptop", default);
        var rotated = await tokens.RotateAsync(phone, null, default);
        Assert.NotNull(rotated);
        Assert.NotEqual(phone, rotated.Value.Raw);
        var sessions = await tokens.SessionsAsync(user.UserId, rotated.Value.SessionId, default);
        Assert.Equal(2, sessions.Count);
        Assert.Single(sessions, s => s.Current && s.Device == "iPhone");

        // The old phone token comes back: someone copied it. Every session ends, the laptop's too.
        Assert.Null(await tokens.RotateAsync(phone, null, default));
        Assert.Null(await tokens.RotateAsync(rotated.Value.Raw, null, default));
        Assert.Null(await tokens.RotateAsync(laptop, null, default));
        Assert.Empty(await tokens.SessionsAsync(user.UserId, null, default));
    }

    [Fact]
    public async Task Signing_out_a_device_ends_only_that_device()
    {
        var user = await SignInAsync(new ExternalIdentity("google", Sub(), Email(), true, "Pat"));
        await using var scope = pg.Services.CreateAsyncScope();
        var tokens = scope.ServiceProvider.GetRequiredService<RefreshTokens>();
        var phone = await tokens.IssueAsync(user.UserId, "iPhone", default);
        var laptop = await tokens.IssueAsync(user.UserId, "Laptop", default);

        await tokens.RevokeAsync(phone, default);
        Assert.Null(await tokens.RotateAsync(phone, null, default));
        var still = await tokens.RotateAsync(laptop, null, default);
        Assert.NotNull(still);

        var session = (await tokens.SessionsAsync(user.UserId, null, default)).Single();
        Assert.True(await tokens.RevokeSessionAsync(user.UserId, session.Id, default));
        Assert.Null(await tokens.RotateAsync(still.Value.Raw, null, default));
    }

    [Fact]
    public async Task A_token_stops_working_when_its_membership_is_gone_or_the_user_is_disabled()
    {
        var owner = await SignInAsync(new ExternalIdentity("google", Sub(), Email(), true, "Owner"));
        var adult = await SignInAsync(new ExternalIdentity("google", Sub(), Email(), true, "Adult"), await InviteAsync(owner));
        await using var scope = pg.Services.CreateAsyncScope();
        var accounts = scope.ServiceProvider.GetRequiredService<Accounts>();
        var db = Db(scope);

        Assert.Equal((true, HouseholdRole.Adult), await accounts.MembershipAsync(adult.UserId, owner.HouseholdId, default));
        Assert.Null(await accounts.MembershipAsync(adult.UserId, owner.HouseholdId + 100_000, default));

        await db.Users.Where(u => u.UserId == adult.UserId).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false));
        Assert.Equal((false, HouseholdRole.Adult), await accounts.MembershipAsync(adult.UserId, owner.HouseholdId, default));
        Assert.Null(await accounts.CurrentAsync(adult.UserId, default));

        await db.HouseholdMemberships.Where(m => m.UserId == adult.UserId).ExecuteDeleteAsync();
        Assert.Null(await accounts.MembershipAsync(adult.UserId, owner.HouseholdId, default));
    }
}
