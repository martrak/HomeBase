using Homebase.Core;
using Homebase.Data.Entities;
using Homebase.Host.FamilyPc;
using Homebase.Host.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Homebase.Data.Tests.PostgresFixture;

namespace Homebase.Data.Tests;

[Collection(PostgresCollection.Name)]
public sealed class HouseholdStoreTests(PostgresFixture pg)
{
    private static readonly DateTime Monday = new(2026, 11, 16);

    private static async Task AddMemberAsync(PostgresFixture pg, long userId, long householdId, string name)
    {
        await using var scope = pg.As(userId, householdId);
        Calendar(scope).Open(write: true).SaveMember(new Member { Name = name, Role = Role.Child }, Actor.User);
        await Calendar(scope).CommitAsync();
    }

    [Fact]
    public async Task A_write_commits_and_a_cold_load_sees_the_same_calendar()
    {
        var (user, home) = await pg.NewHouseholdAsync();
        await using (var scope = pg.As(user, home))
        {
            var store = Calendar(scope).Open(write: true);
            store.SaveMember(new Member { Name = "Mia", Role = Role.Child }, Actor.User);
            store.CreateEvent(new CalendarEvent { Title = "Swim", Members = ["mia"], Start = Monday.AddHours(17), End = Monday.AddHours(18) }, Actor.User);
            store.AppendNote("Swim bag lives in the hall", Actor.Assistant);
            await Calendar(scope).CommitAsync();
        }

        await using (var scope = pg.As(user, home))
        {
            var store = Calendar(scope).Open(write: false); // nothing cached: loaded from Postgres
            Assert.Single(store.Members);
            Assert.Equal("Swim", Assert.Single(store.Events).Title);
            Assert.Contains("hall", store.Notes);
            var changes = store.Changes();
            Assert.Equal(["notes", "event", "member"], changes.Select(c => c.Entity));
            Assert.Equal([3L, 2L, 1L], changes.Select(c => c.Seq));
            Assert.All(changes, c => Assert.Equal(user, c.UserId));
            Assert.Equal(Actor.Assistant, changes[0].Actor);

            var row = await Db(scope).CalendarDocs.SingleAsync(d => d.Kind == "member");
            Assert.Equal(user, row.CreatedByUserId); // audit fields from the current user
        }
    }

    [Fact]
    public async Task Undo_works_across_requests()
    {
        var (user, home) = await pg.NewHouseholdAsync();
        await AddMemberAsync(pg, user, home, "Leo");
        await using (var scope = pg.As(user, home))
        {
            var store = Calendar(scope).Open(write: true);
            store.Undo(store.Changes().Single().Seq, Actor.User);
            await Calendar(scope).CommitAsync();
        }
        await using (var scope = pg.As(user, home))
        {
            var store = Calendar(scope).Open(write: false);
            Assert.Empty(store.Members);
            Assert.True(store.Changes().Last().Undone);
        }
    }

    [Fact]
    public async Task A_write_that_is_not_committed_is_rolled_back()
    {
        var (user, home) = await pg.NewHouseholdAsync();
        await using (var scope = pg.As(user, home))
            Calendar(scope).Open(write: true).SaveMember(new Member { Name = "Ghost", Role = Role.Child }, Actor.User);
        await using (var scope = pg.As(user, home))
            Assert.Empty(Calendar(scope).Open(write: false).Members);
    }

    [Fact]
    public async Task One_household_cannot_see_or_change_another()
    {
        var (userA, a) = await pg.NewHouseholdAsync("A");
        var (userB, b) = await pg.NewHouseholdAsync("B");
        await AddMemberAsync(pg, userA, a, "Secret");

        await using var scope = pg.As(userB, b);
        Assert.Empty(Calendar(scope).Open(write: false).Members);
        var db = Db(scope);
        Assert.False(await db.CalendarDocs.AnyAsync(d => d.HouseholdId == a)); // the household filter hides it

        // Even a row loaded around the filter can't be saved from another household's scope.
        var stolen = await db.CalendarDocs.IgnoreQueryFilters().SingleAsync(d => d.HouseholdId == a && d.Kind == "member");
        stolen.Json = "{}";
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();
        db.CalendarDocs.Add(new CalendarDoc { HouseholdId = a, Kind = "member", DocId = "planted", Json = "{}" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Simultaneous_writes_to_one_household_take_turns()
    {
        var (user, home) = await pg.NewHouseholdAsync();
        var firstHasLock = new TaskCompletionSource();
        var release = new TaskCompletionSource();

        var first = Task.Run(async () =>
        {
            await using var scope = pg.As(user, home);
            Calendar(scope).Open(write: true).SaveMember(new Member { Name = "First", Role = Role.Child }, Actor.User);
            firstHasLock.SetResult();
            await release.Task;
            await Calendar(scope).CommitAsync();
        });
        await firstHasLock.Task;

        var second = Task.Run(async () =>
        {
            await using var scope = pg.As(user, home);
            // Blocks on the household row until the first commits, then loads its member.
            var store = Calendar(scope).Open(write: true);
            Assert.Contains(store.Members, m => m.Name == "First");
            store.SaveMember(new Member { Name = "Second", Role = Role.Child }, Actor.User);
            await Calendar(scope).CommitAsync();
        });

        await Task.Delay(300);
        Assert.False(second.IsCompleted); // still waiting for the lock
        release.SetResult();
        await Task.WhenAll(first, second);

        await using var check = pg.As(user, home);
        var household = await Db(check).Households.SingleAsync(h => h.HouseholdId == home);
        Assert.Equal(2, household.LastSeq);
        Assert.Equal(2, household.Version);
        Assert.Equal(2, Calendar(check).Open(write: false).Members.Count);
    }

    [Fact]
    public async Task Different_households_write_in_parallel()
    {
        var (userA, a) = await pg.NewHouseholdAsync("A");
        var (userB, b) = await pg.NewHouseholdAsync("B");
        await using var scopeA = pg.As(userA, a);
        Calendar(scopeA).Open(write: true).SaveMember(new Member { Name = "Holding A", Role = Role.Child }, Actor.User);
        // A holds its lock; B's write must not wait for it.
        var b_done = Task.Run(() => AddMemberAsync(pg, userB, b, "B kid"));
        Assert.Same(b_done, await Task.WhenAny(b_done, Task.Delay(TimeSpan.FromSeconds(10))));
        await Calendar(scopeA).CommitAsync();
    }

    [Fact]
    public async Task Sync_reports_what_changed_since_a_version()
    {
        var (user, home) = await pg.NewHouseholdAsync();
        await AddMemberAsync(pg, user, home, "One");
        await using (var scope = pg.As(user, home))
        {
            Calendar(scope).Open(write: true).CreateEvent(new CalendarEvent { Title = "Dentist", Members = ["one"], Start = Monday.AddHours(9), End = Monday.AddHours(10) }, Actor.User);
            await Calendar(scope).CommitAsync();
        }
        await using var check = pg.As(user, home);
        var sync = await HouseholdSync.SinceAsync(Db(check), home, 1);
        Assert.Equal(2, sync.Version);
        Assert.Equal(["event"], sync.Entities);
        Assert.False(sync.All);
        Assert.Empty((await HouseholdSync.SinceAsync(Db(check), home, 2)).Entities);
    }

    [Fact]
    public async Task A_read_only_request_drops_proposal_expiry_and_refuses_other_writes()
    {
        var (user, home) = await pg.NewHouseholdAsync();
        await AddMemberAsync(pg, user, home, "Kid");
        await using var scope = pg.As(user, home);
        var store = Calendar(scope).Open(write: false);
        Assert.Throws<ReadOnlyRequestException>(() => store.SaveMember(new Member { Name = "Nope", Role = Role.Child }, Actor.User));
        Calendar(scope).Proposals.ExpireStale(); // allowed: worked out while reading, saved by the sweep
    }

    [Fact]
    public async Task Importer_brings_a_family_pc_across()
    {
        var source = Path.Combine(Path.GetTempPath(), "homebase-import-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(source, "imports"));
        await File.WriteAllTextAsync(Path.Combine(source, "notes.md"), "- Grandma has a key\n");
        await File.WriteAllTextAsync(Path.Combine(source, "imports", "letter.txt"), "school letter");
        var member = new Member { Id = "mia", Name = "Mia", Role = Role.Child };
        var at = new DateTime(2025, 9, 1, 8, 0, 0);
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(source, "homebase.db")};Pooling=false"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE docs (kind TEXT NOT NULL, id TEXT NOT NULL, json TEXT NOT NULL, PRIMARY KEY (kind, id));
                CREATE TABLE changes (seq INTEGER PRIMARY KEY AUTOINCREMENT, json TEXT NOT NULL);
                INSERT INTO docs VALUES ('member', 'mia', $m);
                INSERT INTO changes (seq, json) VALUES (41, $c1), (57, $c2);
                """;
            cmd.Parameters.AddWithValue("$m", Json.Serialize(member));
            cmd.Parameters.AddWithValue("$c1", Json.Serialize(new ChangeEntry { Seq = 41, At = at, Entity = "member", EntityId = "mia", Action = "create", Summary = "Added Mia" }));
            cmd.Parameters.AddWithValue("$c2", Json.Serialize(new ChangeEntry { Seq = 57, At = at.AddDays(1), Entity = "notes", EntityId = "notes", Action = "update", Summary = "Edited notes" }));
            cmd.ExecuteNonQuery();
        }

        // The importer targets the local owner's household; give it a fresh one for this test.
        var (user, home) = await pg.NewHouseholdAsync("Imported");
        var owner = new LocalOwnerForTest(user, home);
        var importer = new SqliteImporter(pg.Services.GetRequiredService<IServiceScopeFactory>(),
            pg.Services.GetRequiredService<Homebase.Host.AppOptions>(), owner.Owner, Microsoft.Extensions.Logging.Abstractions.NullLogger<SqliteImporter>.Instance);
        var result = await importer.ImportAsync(source);
        Assert.Equal((2, 2, 1), (result.Documents, result.Changes, result.Files));

        await using var scope = pg.As(user, home);
        var store = Calendar(scope).Open(write: false);
        Assert.Equal("Mia", Assert.Single(store.Members).Name);
        Assert.Contains("Grandma", store.Notes);
        var changes = store.Changes();
        Assert.Equal([2L, 1L], changes.Select(c => c.Seq)); // renumbered, order kept
        Assert.Equal(at, changes[1].At);                    // timestamps kept
        Assert.True(File.Exists(Path.Combine(pg.DataDir, "imports", "letter.txt")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => importer.ImportAsync(source)); // not into a non-empty household

        // Into a signed-in account's new household, replacing its starter calendar; the account stays linked.
        var email = $"m{Guid.NewGuid():N}@example.com";
        Homebase.Host.Auth.SignedIn mia;
        await using (var signIn = pg.Services.CreateAsyncScope())
            mia = await signIn.ServiceProvider.GetRequiredService<Homebase.Host.Auth.Accounts>().SignInAsync(
                new Homebase.Host.Auth.ExternalIdentity("google", Guid.NewGuid().ToString("N"), email, true, "Mia Jones", "Mia", "Jones"), null, "America/New_York", default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => importer.ImportAsync(source, email));
        await importer.ImportAsync(source, email, replace: true);
        await using (var into = pg.As(mia.UserId, mia.HouseholdId))
        {
            var imported = Calendar(into).Open(write: false);
            Assert.Equal("Mia", Assert.Single(imported.Members).Name);
            Assert.Equal(2, imported.Changes().Count);
            Assert.Equal("mia", (await Db(into).HouseholdMemberships.SingleAsync(m => m.UserId == mia.UserId)).MemberId);
        }
        try { Directory.Delete(source, true); } catch (IOException) { }
    }

    /// <summary>A <see cref="LocalOwner"/> pointing at a given household, built through its public seeding path.</summary>
    private sealed class LocalOwnerForTest
    {
        public LocalOwner Owner { get; } = new();
        public LocalOwnerForTest(long userId, long householdId)
        {
            typeof(LocalOwner).GetProperty(nameof(LocalOwner.UserId))!.SetValue(Owner, userId);
            typeof(LocalOwner).GetProperty(nameof(LocalOwner.HouseholdId))!.SetValue(Owner, householdId);
        }
    }
}
