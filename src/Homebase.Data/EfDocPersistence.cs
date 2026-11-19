using Homebase.Core;
using Homebase.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Data;

/// <summary>
/// One household's documents for one request, in Postgres. Writes are tracked and saved when the
/// <see cref="HouseholdSession"/> commits. Change-log numbers come from the locked household row.
/// Every query names the household explicitly, on top of the context's household filter.
/// </summary>
public sealed class EfDocPersistence : IDocPersistence
{
    private readonly HomebaseDbContext _db;
    private readonly long _householdId;
    private readonly Household? _locked;
    private readonly long? _userId;
    private readonly Dictionary<(string Kind, string Id), CalendarDoc> _tracked = [];

    /// <param name="locked">The household row, loaded with <c>FOR UPDATE</c>; null for a read-only request.</param>
    internal EfDocPersistence(HomebaseDbContext db, long householdId, Household? locked, long? userId)
    {
        _db = db;
        _householdId = householdId;
        _locked = locked;
        _userId = userId;
    }

    public bool CanWrite => _locked is not null;

    /// <summary>Set when a write was made, so the session knows to record a new version.</summary>
    internal bool Dirty { get; private set; }

    public IEnumerable<(string Kind, string Id, string Json)> LoadAll()
    {
        var query = _db.CalendarDocs.Where(d => d.HouseholdId == _householdId);
        if (!CanWrite) return query.AsNoTracking().Select(d => new { d.Kind, d.DocId, d.Json }).AsEnumerable().Select(d => (d.Kind, d.DocId, d.Json)).ToList();

        foreach (var doc in query.ToList()) _tracked[(doc.Kind, doc.DocId)] = doc;
        return _tracked.Values.Select(d => (d.Kind, d.DocId, d.Json)).ToList();
    }

    public void Put(string kind, string id, string json)
    {
        if (!Writable(kind)) return;
        if (_tracked.TryGetValue((kind, id), out var doc))
        {
            if (_db.Entry(doc).State == EntityState.Deleted) _db.Entry(doc).State = EntityState.Modified;
            doc.Json = json;
        }
        else
        {
            doc = new CalendarDoc { HouseholdId = _householdId, Kind = kind, DocId = id, Json = json };
            _db.CalendarDocs.Add(doc);
            _tracked[(kind, id)] = doc;
        }
    }

    public void Remove(string kind, string id)
    {
        if (!Writable(kind)) return;
        if (!_tracked.Remove((kind, id), out var doc)) return;
        if (_db.Entry(doc).State == EntityState.Added) _db.Entry(doc).State = EntityState.Detached;
        else _db.CalendarDocs.Remove(doc);
    }

    public long AppendChange(ChangeEntry entry)
    {
        Writable("change");
        entry.Seq = ++_locked!.LastSeq;
        entry.UserId = _userId;
        _db.ChangeLog.Add(new ChangeLogEntry { HouseholdId = _householdId, Seq = entry.Seq, Json = Json.Serialize(entry) });
        return entry.Seq;
    }

    public void UpdateChange(ChangeEntry entry)
    {
        Writable("change");
        var row = _db.ChangeLog.Local.FirstOrDefault(c => c.HouseholdId == _householdId && c.Seq == entry.Seq)
            ?? _db.ChangeLog.SingleOrDefault(c => c.HouseholdId == _householdId && c.Seq == entry.Seq)
            ?? throw new StoreException($"Unknown change #{entry.Seq}.");
        row.Json = Json.Serialize(entry);
    }

    public ChangeEntry? GetChange(long seq)
    {
        var row = _db.ChangeLog.Local.FirstOrDefault(c => c.HouseholdId == _householdId && c.Seq == seq)
            ?? _db.ChangeLog.AsNoTracking().SingleOrDefault(c => c.HouseholdId == _householdId && c.Seq == seq);
        return row is null ? null : Json.Deserialize<ChangeEntry>(row.Json);
    }

    public IEnumerable<ChangeEntry> ChangesNewestFirst()
    {
        // Entries added in this request come first (they're newest), then the saved log, a page at a time.
        var pending = _db.ChangeLog.Local.Where(c => c.HouseholdId == _householdId && _db.Entry(c).State == EntityState.Added)
            .OrderByDescending(c => c.Seq).Select(c => c.Json).ToList();
        foreach (var json in pending) yield return Json.Deserialize<ChangeEntry>(json);

        var below = pending.Count > 0 ? Json.Deserialize<ChangeEntry>(pending[^1]).Seq : long.MaxValue;
        const int page = 200;
        while (true)
        {
            var rows = _db.ChangeLog.AsNoTracking()
                .Where(c => c.HouseholdId == _householdId && c.Seq < below)
                .OrderByDescending(c => c.Seq).Take(page)
                .Select(c => new { c.Seq, c.Json }).ToList();
            foreach (var r in rows) yield return Json.Deserialize<ChangeEntry>(r.Json);
            if (rows.Count < page) yield break;
            below = rows[^1].Seq;
        }
    }

    /// <summary>Read-only requests drop proposal writes (expiry worked out while listing; the sweep saves it)
    /// and refuse anything else.</summary>
    private bool Writable(string kind)
    {
        if (CanWrite) { Dirty = true; return true; }
        if (kind == "proposal") return false;
        throw new ReadOnlyRequestException("A read-only request tried to change the calendar.");
    }
}
