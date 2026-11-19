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

    public async Task<Result> ImportAsync(string sourceDir, CancellationToken ct = default)
    {
        var dbPath = Path.Combine(sourceDir, "homebase.db");
        if (!File.Exists(dbPath)) throw new FileNotFoundException($"No homebase.db in {sourceDir}.");
        if (!owner.Ready) throw new InvalidOperationException("The local household isn't set up yet.");

        var (docs, changes) = ReadSqlite(dbPath);
        var notesPath = Path.Combine(sourceDir, "notes.md");
        if (File.Exists(notesPath)) docs.Add(("notes", "notes", System.Text.Json.JsonSerializer.Serialize(await File.ReadAllTextAsync(notesPath, ct))));

        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ScopedCurrentUser>().Set(owner.UserId, owner.HouseholdId);
        var db = scope.ServiceProvider.GetRequiredService<HomebaseDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var household = await db.Households
            .FromSql($"SELECT * FROM \"Households\" WHERE \"HouseholdId\" = {owner.HouseholdId} FOR UPDATE")
            .AsTracking().SingleAsync(ct);
        if (await db.CalendarDocs.AnyAsync(ct) || await db.ChangeLog.AnyAsync(ct))
            throw new InvalidOperationException("This household already has calendar data; import only into an empty one.");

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
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var files = CopyImports(Path.Combine(sourceDir, "imports"), Path.Combine(options.DataDirectory, "imports"));
        logger.LogInformation("Imported family PC data: HouseholdId={HouseholdId} Documents={Documents} Changes={Changes} Files={Files}",
            household.HouseholdId, docs.Count, changes.Count, files);
        return new Result(docs.Count, changes.Count, files);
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
