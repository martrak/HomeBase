namespace Homebase.Core;

/// <summary>
/// Where one household's documents and change log are kept. <see cref="CalendarStore"/> holds the rules and
/// works in memory; this is only storage. In-memory for tests; Postgres through EF Core in the host
/// (<c>Homebase.Data.EfDocPersistence</c>), where one instance lives for one request.
/// </summary>
public interface IDocPersistence
{
    /// <summary>False for a read-only request: proposal writes (expiry worked out while reading) are dropped,
    /// any other write throws.</summary>
    bool CanWrite { get; }

    IEnumerable<(string Kind, string Id, string Json)> LoadAll();
    void Put(string kind, string id, string json);
    void Remove(string kind, string id);

    /// <summary>Stores a new entry and returns its sequence number (per household, increasing).</summary>
    long AppendChange(ChangeEntry entry);
    void UpdateChange(ChangeEntry entry);
    ChangeEntry? GetChange(long seq);
    /// <summary>The change log, newest first; enumerated lazily so callers can stop early.</summary>
    IEnumerable<ChangeEntry> ChangesNewestFirst();
}

/// <summary>Thrown when a read-only request tries to change the calendar.</summary>
public sealed class ReadOnlyRequestException(string message) : InvalidOperationException(message);
