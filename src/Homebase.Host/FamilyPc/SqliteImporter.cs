using Homebase.Core;
using Homebase.Data;
using Homebase.Data.Entities;
using Homebase.Host.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Host.FamilyPc;

/// <summary>
/// Brings a family PC's data (the self-hosted Homebase folder: <c>homebase.db</c>, <c>notes.md</c>, <c>imports/</c>)
/// into the local owner's household: the documents as they are, and the change log renumbered in order with
/// its timestamps kept, so history and undo carry on. The local half of phase 5; the only code that reads SQLite.
/// Refuses if the household already has calendar data.
/// </summary>
public sealed class SqliteImporter(IServiceScopeFactory scopes, AppOptions options, LocalOwner owner, ILogger<SqliteImporter> logger)
{
    public sealed record Result(int Documents, int Changes, int Files);

    /// <param name="intoEmail">Import into the household of the account with this email (signed in at least once)
    /// instead of the local owner's.</param>
    /// <param name="replace">Replace the household's calendar data (a new household's starter member, places and
    /// settings) instead of refusing. Conversations, accounts and invites stay.</param>
    public async Task<Result> ImportAsync(string sourceDir, string? intoEmail = null, bool replace = false, CancellationToken ct = default)
    {
        var dbPath = Path.Combine(sourceDir, "homebase.db");
        if (!File.Exists(dbPath)) throw new FileNotFoundException($"No homebase.db in {sourceDir}.");

        var (docs, changes) = ReadSqlite(dbPath);
        var notesPath = Path.Combine(sourceDir, "notes.md");
        if (File.Exists(notesPath)) docs.Add(("notes", "notes", System.Text.Json.JsonSerializer.Serialize(await File.ReadAllTextAsync(notesPath, ct))));

        var (userId, householdId) = await TargetAsync(intoEmail, ct);
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ScopedCurrentUser>().Set(userId, householdId);
        var db = scope.ServiceProvider.GetRequiredService<HomebaseDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var household = await db.Households
            .FromSql($"SELECT * FROM \"Households\" WHERE \"HouseholdId\" = {householdId} FOR UPDATE")
            .AsTracking().SingleAsync(ct);
        if (await db.CalendarDocs.AnyAsync(ct) || await db.ChangeLog.AnyAsync(ct))
        {
            if (!replace) throw new InvalidOperationException("This household already has calendar data; import only into an empty one (or pass --replace).");
            await db.CalendarDocs.ExecuteDeleteAsync(ct);
            await db.ChangeLog.ExecuteDeleteAsync(ct);
        }

        foreach (var (kind, id, json) in docs)
            db.CalendarDocs.Add(new CalendarDoc { HouseholdId = household.HouseholdId, Kind = kind, DocId = id, Json = json });

        long seq = 0;
        foreach (var json in changes)
        {
            var entry = Json.Deserialize<ChangeEntry>(json);
            entry.Seq = ++seq;
            db.ChangeLog.Add(new ChangeLogEntry { HouseholdId = household.HouseholdId, Seq = seq, Json = Json.Serialize(entry) });
        }
        household.LastSeq = seq;
        household.Version++;
        db.HouseholdWrites.Add(new HouseholdWrite { HouseholdId = household.HouseholdId, Version = household.Version, Entities = "import", AtUtc = DateTime.UtcNow });
        if (docs.FirstOrDefault(d => d.Kind == "settings").Json is { } settingsJson
            && Json.Deserialize<HouseholdSettings>(settingsJson).HouseholdName is { Length: > 0 } name)
            household.Name = name;
        await RelinkMembersAsync(db, household.HouseholdId, docs.Where(d => d.Kind == "member").Select(d => Json.Deserialize<Member>(d.Json)).ToList(), ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var files = CopyImports(Path.Combine(sourceDir, "imports"), Path.Combine(options.DataDirectory, "imports"));
        logger.LogInformation("Imported family PC data: HouseholdId={HouseholdId} Documents={Documents} Changes={Changes} Files={Files}",
            household.HouseholdId, docs.Count, changes.Count, files);
        return new Result(docs.Count, changes.Count, files);
    }

    private async Task<(long UserId, long HouseholdId)> TargetAsync(string? intoEmail, CancellationToken ct)
    {
        if (intoEmail is null)
        {
            if (!owner.Ready) throw new InvalidOperationException("The local household isn't set up yet.");
            return (owner.UserId, owner.HouseholdId);
        }
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomebaseDbContext>();
        var email = intoEmail.Trim().ToLowerInvariant();
        var target = await db.Users.Where(u => u.Email == email)
            .Join(db.HouseholdMemberships, u => u.UserId, m => m.UserId, (u, m) => new { u.UserId, m.HouseholdId, m.HouseholdMembershipId })
            .OrderBy(x => x.HouseholdMembershipId).FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException($"No account with the email {intoEmail} in a household. Sign in once first.");
        return (target.UserId, target.HouseholdId);
    }

    /// <summary>
    /// The household's accounts pointed at members that the import replaced: keep each link whose member id still
    /// exists, otherwise link to the one imported member with the account's first name, otherwise clear it.
    /// </summary>
    private static async Task RelinkMembersAsync(HomebaseDbContext db, long householdId, List<Member> members, CancellationToken ct)
    {
        var rows = await db.HouseholdMemberships.Where(m => m.HouseholdId == householdId)
            .Join(db.Users, m => m.UserId, u => u.UserId, (m, u) => new { Membership = m, u.GivenName })
            .ToListAsync(ct);
        var ids = members.Select(m => m.Id).ToHashSet();
        foreach (var r in rows) if (r.Membership.MemberId is { } id && !ids.Contains(id)) r.Membership.MemberId = null;
        foreach (var r in rows.Where(r => r.Membership.MemberId is null && r.GivenName is not null))
        {
            var taken = rows.Select(x => x.Membership.MemberId).OfType<string>().ToHashSet();
            var match = members.Where(m => string.Equals(m.Name, r.GivenName, StringComparison.OrdinalIgnoreCase) && !taken.Contains(m.Id)).ToList();
            if (match.Count == 1) r.Membership.MemberId = match[0].Id;
        }
    }

    private static (List<(string Kind, string Id, string Json)> Docs, List<string> Changes) ReadSqlite(string path)
    {
        var docs = new List<(string, string, string)>();
        var changes = new List<string>();
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT kind, id, json FROM docs";
            using var r = cmd.ExecuteReader();
            while (r.Read()) docs.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT json FROM changes ORDER BY seq";
            using var r = cmd.ExecuteReader();
            while (r.Read()) changes.Add(r.GetString(0));
        }
        return (docs, changes);
    }

    private static int CopyImports(string from, string to)
    {
        if (!Directory.Exists(from)) return 0;
        Directory.CreateDirectory(to);
        var copied = 0;
        foreach (var file in Directory.EnumerateFiles(from))
        {
            var dest = Path.Combine(to, Path.GetFileName(file));
            if (File.Exists(dest)) continue;
            File.Copy(file, dest);
            copied++;
        }
        return copied;
    }
}
