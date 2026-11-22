using Homebase.Core;
using Homebase.Data.Entities;
using Homebase.Data.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Homebase.Data;

/// <summary>What a committed write changed: the household's new version and the entity kinds.</summary>
public sealed record HouseholdChange(long HouseholdId, long Version, IReadOnlyList<string> Entities);

/// <summary>
/// One household's calendar for one request or job (scoped). Nothing is cached between requests: opening
/// loads the household's documents in one query.
/// <list type="bullet">
/// <item>Read: no transaction, no lock.</item>
/// <item>Write: a transaction that starts with <c>SELECT … FOR UPDATE</c> on the household row, so writes
/// within one household take turns while different households run in parallel. <see cref="CommitAsync"/>
/// saves, records the new version and commits; disposing without committing rolls back.</item>
/// </list>
/// </summary>
public sealed class HouseholdSession(HomebaseDbContext db, ICurrentUserService currentUser) : IAsyncDisposable, IDisposable
{
    private IDbContextTransaction? _tx;
    private EfDocPersistence? _persistence;
    private readonly SortedSet<string> _changed = new(StringComparer.Ordinal);
    private CalendarStore? _store;

    public bool IsOpen => _store is not null;
    public bool IsWrite => _persistence?.CanWrite == true;
    public long HouseholdId { get; private set; }

    /// <summary>The household's store; <see cref="Open"/> first.</summary>
    public CalendarStore Store => _store ?? throw new InvalidOperationException("The household session isn't open.");

    /// <summary>Loads the current user's household, locking it for a write.</summary>
    public CalendarStore Open(bool write, IClock? clock = null)
    {
        if (_store is not null)
        {
            if (write && !IsWrite) throw new InvalidOperationException("This session was opened read-only.");
            return _store;
        }
        HouseholdId = currentUser.HouseholdId ?? throw new InvalidOperationException("No household in context.");

        Household? locked = null;
        if (write)
        {
            _tx = db.Database.BeginTransaction();
            locked = db.Households
                .FromSql($"SELECT * FROM \"Households\" WHERE \"HouseholdId\" = {HouseholdId} FOR UPDATE")
                .AsTracking()
                .SingleOrDefault() ?? throw new InvalidOperationException($"Household {HouseholdId} doesn't exist.");
        }
        _persistence = new EfDocPersistence(db, HouseholdId, locked, currentUser.UserId);
        _store = new CalendarStore(_persistence, clock);
        _store.Changed += entity => { if (IsWrite) _changed.Add(entity); };
        return _store;
    }

    /// <summary>Saves and commits a write. Returns what changed (null if nothing did, or for a read).
    /// Publish the change only after this returns, outside the lock.</summary>
    public async Task<HouseholdChange?> CommitAsync(CancellationToken ct = default)
    {
        if (!IsWrite || _tx is null) return null;
        HouseholdChange? change = null;
        if (_persistence!.Dirty)
        {
            var household = db.Households.Local.Single(h => h.HouseholdId == HouseholdId);
            household.Version++;
            // The household row keeps the calendar's name too, for the household switcher (which reads no stores).
            if (_store!.Settings.HouseholdName?.Trim() is { Length: > 0 } name) household.Name = name.Length > 200 ? name[..200] : name;
            var entities = _changed.Count > 0 ? _changed.ToList() : ["calendar"];
            db.HouseholdWrites.Add(new HouseholdWrite
            {
                HouseholdId = HouseholdId,
                Version = household.Version,
                Entities = string.Join(',', entities),
                AtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(ct);
            change = new HouseholdChange(HouseholdId, household.Version, entities);
        }
        await _tx.CommitAsync(ct);
        await _tx.DisposeAsync();
        _tx = null;
        return change;
    }

    public async ValueTask DisposeAsync()
    {
        if (_tx is not null)
        {
            await _tx.RollbackAsync();
            await _tx.DisposeAsync();
            _tx = null;
        }
    }

    /// <summary>For a scope disposed synchronously: rolls back an uncommitted write.</summary>
    public void Dispose()
    {
        if (_tx is not null)
        {
            _tx.Rollback();
            _tx.Dispose();
            _tx = null;
        }
    }
}
