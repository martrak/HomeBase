namespace Homebase.Core;

/// <summary>Keeps documents in memory. For tests; a new <see cref="CalendarStore"/> over the same instance sees
/// what an earlier one saved, like a restart.</summary>
public sealed class InMemoryDocPersistence : IDocPersistence
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Kind, string Id), string> _docs = [];
    private readonly SortedDictionary<long, string> _changes = [];
    private long _seq;

    public bool CanWrite => true;

    public IEnumerable<(string Kind, string Id, string Json)> LoadAll()
    {
        lock (_gate) return _docs.Select(d => (d.Key.Kind, d.Key.Id, d.Value)).ToList();
    }

    public void Put(string kind, string id, string json) { lock (_gate) _docs[(kind, id)] = json; }

    public void Remove(string kind, string id) { lock (_gate) _docs.Remove((kind, id)); }

    public long AppendChange(ChangeEntry entry)
    {
        lock (_gate)
        {
            entry.Seq = ++_seq;
            _changes[entry.Seq] = Json.Serialize(entry);
            return entry.Seq;
        }
    }

    public void UpdateChange(ChangeEntry entry) { lock (_gate) _changes[entry.Seq] = Json.Serialize(entry); }

    public ChangeEntry? GetChange(long seq)
    {
        lock (_gate) return _changes.TryGetValue(seq, out var json) ? Json.Deserialize<ChangeEntry>(json) : null;
    }

    public IEnumerable<ChangeEntry> ChangesNewestFirst()
    {
        List<string> snapshot;
        lock (_gate) snapshot = _changes.Values.Reverse().ToList();
        return snapshot.Select(Json.Deserialize<ChangeEntry>);
    }
}
