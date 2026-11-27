using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Homebase.Core;

/// <summary>
/// The source of truth for one household: members, places, events, accepted gaps, settings, notes and
/// proposals, with an append-only change log. Everything is held in memory (a household is small) and written
/// through to an <see cref="IDocPersistence"/>. In the host a store lives for one request, loaded from Postgres.
/// The store enforces the rules in the data model, so neither the UI nor Claude can save invalid data.
/// Reads return copies.
/// </summary>
public sealed class CalendarStore
{
    private readonly object _gate = new();
    private readonly IDocPersistence _db;
    private string _notes = "";
    private readonly Dictionary<string, Member> _members = [];
    private readonly Dictionary<string, Place> _places = [];
    private readonly Dictionary<string, CalendarEvent> _events = [];
    private readonly Dictionary<string, AcceptedGap> _gaps = [];
    private readonly Dictionary<string, Proposal> _proposals = [];
    private HouseholdSettings _settings = new();
    private readonly Dictionary<string, Holiday> _holidays = [];
    private readonly Dictionary<string, AcceptedProblem> _accepted = [];

    public IClock Clock { get; }

    /// <summary>Raised after any write, with the entity kind (member, place, event, gap, notes, settings, proposal).</summary>
    public event Action<string>? Changed;

    public CalendarStore(IDocPersistence persistence, IClock? clock = null)
    {
        _db = persistence;
        Load();
        Clock = clock ?? new SystemClock(() => Time.Zone);
        if (!_places.Values.Any(p => p.IsHome))
        {
            var home = new Place { Id = "home", Name = "Home", IsHome = true };
            _places[home.Id] = home;
            // A read-only request on a brand-new household shows the home place without saving it; the first write saves it.
            if (_db.CanWrite) Put("place", home.Id, home);
        }
    }

    public HouseholdTime Time => new(HouseholdTime.FindZone(_settings.TimeZone));

    // ------------------------------------------------------------------ persistence

    private void Load()
    {
        foreach (var (kind, _, json) in _db.LoadAll())
        {
            switch (kind)
            {
                case "member": var m = Json.Deserialize<Member>(json); _members[m.Id] = m; break;
                case "place": var p = Json.Deserialize<Place>(json); _places[p.Id] = p; break;
                case "event": var e = Json.Deserialize<CalendarEvent>(json); _events[e.Id] = e; break;
                case "gap": var g = Json.Deserialize<AcceptedGap>(json); _gaps[g.Id] = g; break;
                case "holiday": var hd = Json.Deserialize<Holiday>(json); _holidays[hd.Id] = hd; break;
                case "accepted": var ap = Json.Deserialize<AcceptedProblem>(json); _accepted[ap.Id] = ap; break;
                case "proposal": var pr = Json.Deserialize<Proposal>(json); _proposals[pr.Id] = pr; break;
                case "settings": _settings = Json.Deserialize<HouseholdSettings>(json); break;
                case "notes": _notes = JsonSerializer.Deserialize<string>(json) ?? ""; break;
            }
        }
    }

    private void Put<T>(string kind, string id, T value) => _db.Put(kind, id, Json.Serialize(value));

    private void Remove(string kind, string id) => _db.Remove(kind, id);

    private void Log(Actor actor, string entity, string id, string action, string summary, object? before, object? after)
    {
        var entry = new ChangeEntry
        {
            At = Clock.Now,
            Actor = actor,
            Entity = entity,
            EntityId = id,
            Action = action,
            Summary = summary,
            Before = before is null ? null : before as string ?? Json.Serialize(before),
            After = after is null ? null : after as string ?? Json.Serialize(after),
        };
        entry.Seq = _db.AppendChange(entry);
        _recording?.Add(entry.Seq);
    }

    private List<long>? _recording;

    /// <summary>Runs <paramref name="write"/> and returns the sequence numbers of the change-log entries it wrote.</summary>
    public List<long> Record(Action write)
    {
        var outer = _recording;
        var seqs = new List<long>();
        _recording = seqs;
        try { write(); }
        finally { _recording = outer; outer?.AddRange(seqs); }
        return seqs;
    }

    private void UpdateChange(ChangeEntry entry) => _db.UpdateChange(entry);

    private void Raise(string entity) => Changed?.Invoke(entity);

    // ------------------------------------------------------------------ ids

    private static string RandomId(string prefix) => prefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-') is { Length: > 0 } s ? s : "item";
    }

    private static string UniqueSlug(string name, ICollection<string> taken)
    {
        var baseSlug = Slug(name);
        var slug = baseSlug;
        for (var i = 2; taken.Contains(slug); i++) slug = $"{baseSlug}-{i}";
        return slug;
    }

    // ------------------------------------------------------------------ settings & notes

    public HouseholdSettings Settings { get { lock (_gate) return Json.Clone(_settings); } }

    public HouseholdSettings SaveSettings(HouseholdSettings settings, Actor actor)
    {
        lock (_gate)
        {
            settings.TrustedActions = settings.TrustedActions.Where(a => HouseholdSettings.TrustableActions.Contains(a)).Distinct().ToList();
            HouseholdTime.FindZone(settings.TimeZone);
            var before = _settings;
            _settings = Json.Clone(settings);
            Put("settings", "settings", _settings);
            Log(actor, "settings", "settings", "update", "Changed settings", before, _settings);
        }
        Raise("settings");
        return Settings;
    }

    public string Notes
    {
        get { lock (_gate) return _notes; }
    }

    public void SaveNotes(string text, Actor actor, string? summary = null)
    {
        lock (_gate)
        {
            var before = _notes;
            _notes = text;
            Put("notes", "notes", text);
            Log(actor, "notes", "notes", "update", summary ?? "Edited household notes", JsonSerializer.Serialize(before), JsonSerializer.Serialize(text));
        }
        Raise("notes");
    }

    public void AppendNote(string line, Actor actor)
    {
        var current = Notes;
        var text = current.Length == 0 || current.EndsWith('\n') ? current : current + "\n";
        SaveNotes(text + "- " + line.Trim() + "\n", actor, $"Added note: {line.Trim()}");
    }

    // ------------------------------------------------------------------ members

    public IReadOnlyList<Member> Members { get { lock (_gate) return _members.Values.OrderBy(m => m.Role).ThenBy(m => m.Name).Select(Json.Clone).ToList(); } }

    public Member? GetMember(string id) { lock (_gate) return _members.TryGetValue(id, out var m) ? Json.Clone(m) : null; }

    public void ValidateMember(Member m)
    {
        if (string.IsNullOrWhiteSpace(m.Name)) throw new StoreException("A member needs a name.");
        if (m.Role != Role.Child && m.CanStayAlone) m.CanStayAlone = false;
        if (m.Role == Role.Friend) { m.CanDrive = false; m.WorkHours = []; }
        if (m.Role == Role.Child && m.CanDrive) throw new StoreException("Children can't drive.");
        foreach (var w in m.WorkHours)
            if (w.End <= w.Start) throw new StoreException("Work hours must end after they start.");
    }

    public Member SaveMember(Member member, Actor actor)
    {
        Member saved;
        lock (_gate)
        {
            ValidateMember(member);
            member.Name = member.Name.Trim();
            member.Aliases = member.Aliases.Select(a => a.Trim()).Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var isNew = string.IsNullOrEmpty(member.Id) || !_members.ContainsKey(member.Id);
            if (string.IsNullOrEmpty(member.Id)) member.Id = UniqueSlug(member.Name, _members.Keys);
            _members.TryGetValue(member.Id, out var before);
            saved = Json.Clone(member);
            _members[saved.Id] = saved;
            Put("member", saved.Id, saved);
            Log(actor, "member", saved.Id, isNew ? "create" : "update", isNew ? $"Added {saved.Name} ({saved.Role.ToString().ToLowerInvariant()})" : $"Updated {saved.Name}", before, saved);
        }
        Raise("member");
        return Json.Clone(saved);
    }

    public void DeleteMember(string id, Actor actor)
    {
        lock (_gate)
        {
            if (!_members.TryGetValue(id, out var m)) throw new StoreException($"Unknown member '{id}'.");
            var used = _events.Values.Where(e => e.Members.Contains(id) || e.DriverOut == id || e.DriverBack == id).Select(e => e.Title).Take(3).ToList();
            if (used.Count > 0) throw new StoreException($"{m.Name} is on events ({string.Join(", ", used)}…). Reassign or delete those first.");
            _members.Remove(id);
            Remove("member", id);
            Log(actor, "member", id, "delete", $"Removed {m.Name}", m, null);
        }
        Raise("member");
    }

    // ------------------------------------------------------------------ places

    public IReadOnlyList<Place> Places { get { lock (_gate) return _places.Values.OrderByDescending(p => p.IsHome).ThenBy(p => p.Name).Select(Json.Clone).ToList(); } }

    public Place? GetPlace(string id) { lock (_gate) return _places.TryGetValue(id, out var p) ? Json.Clone(p) : null; }

    public Place Home { get { lock (_gate) return Json.Clone(_places.Values.First(p => p.IsHome)); } }

    public void ValidatePlace(Place p)
    {
        if (string.IsNullOrWhiteSpace(p.Name)) throw new StoreException("A place needs a name.");
        if (p.TravelFromHome is < 0) throw new StoreException("Travel time can't be negative.");
    }

    public Place SavePlace(Place place, Actor actor)
    {
        Place saved;
        lock (_gate)
        {
            ValidatePlace(place);
            var isNew = string.IsNullOrEmpty(place.Id) || !_places.ContainsKey(place.Id);
            if (string.IsNullOrEmpty(place.Id)) place.Id = UniqueSlug(place.Name, _places.Keys);
            if (!place.IsHome && _places.TryGetValue(place.Id, out var existing) && existing.IsHome)
                throw new StoreException("There must be one home place. Mark another place as home first.");
            if (place.IsHome)
                foreach (var other in _places.Values.Where(o => o.IsHome && o.Id != place.Id))
                {
                    other.IsHome = false;
                    Put("place", other.Id, other);
                }
            _places.TryGetValue(place.Id, out var before);
            saved = Json.Clone(place);
            _places[saved.Id] = saved;
            Put("place", saved.Id, saved);
            Log(actor, "place", saved.Id, isNew ? "create" : "update", isNew ? $"Added place {saved.Name}" : $"Updated place {saved.Name}", before, saved);
        }
        Raise("place");
        return Json.Clone(saved);
    }

    public void DeletePlace(string id, Actor actor)
    {
        lock (_gate)
        {
            if (!_places.TryGetValue(id, out var p)) throw new StoreException($"Unknown place '{id}'.");
            if (p.IsHome) throw new StoreException("Home can't be deleted.");
            if (_events.Values.Any(e => e.PlaceId == id)) throw new StoreException($"Events use {p.Name}. Change their location first.");
            _places.Remove(id);
            Remove("place", id);
            Log(actor, "place", id, "delete", $"Removed place {p.Name}", p, null);
        }
        Raise("place");
    }

    // ------------------------------------------------------------------ events

    public IReadOnlyList<CalendarEvent> Events { get { lock (_gate) return _events.Values.Select(Json.Clone).ToList(); } }

    public CalendarEvent? GetEvent(string id) { lock (_gate) return _events.TryGetValue(id, out var e) ? Json.Clone(e) : null; }

    public IReadOnlyList<Occurrence> Occurrences(DateTime from, DateTime to)
    {
        lock (_gate) return Expand(_events.Values.Select(Json.Clone), from, to);
    }

    public static IReadOnlyList<Occurrence> Expand(IEnumerable<CalendarEvent> events, DateTime from, DateTime to) =>
        events.SelectMany(e => RecurrenceRule.Expand(e, from, to)).OrderBy(o => o.Start).ThenBy(o => o.Event.Title).ToList();

    /// <summary>Finds one occurrence by its ID ("evt" or "evt@20261115T0900").</summary>
    public Occurrence? GetOccurrence(string occurrenceId)
    {
        var (eventId, start) = Occurrence.ParseId(occurrenceId);
        var e = GetEvent(eventId);
        if (e is null) return null;
        if (start is null) return new Occurrence(Occurrence.MakeId(e, e.Start), e, e.Start, e.End);
        return RecurrenceRule.Expand(e, start.Value, start.Value.AddMinutes(1)).FirstOrDefault(o => o.Start == start.Value);
    }

    /// <summary>Normalizes and checks an event against the data-model rules. Throws <see cref="StoreException"/>.</summary>
    public const int MaxReminders = 5;
    /// <summary>The earliest a reminder can be: two weeks before.</summary>
    public const int MaxRemindMinutes = 14 * 24 * 60;

    public void ValidateEvent(CalendarEvent e)
    {
        lock (_gate) ValidateEventLocked(e);
    }

    private void ValidateEventLocked(CalendarEvent e)
    {
        e.Title = e.Title?.Trim() ?? "";
        if (e.Title.Length == 0) throw new StoreException("An event needs a title.");
        e.Members = e.Members.Distinct().ToList();
        if (e.Members.Count == 0) throw new StoreException("missing member: every event must name at least one family member.");
        foreach (var id in e.Members)
            if (!_members.ContainsKey(id)) throw new StoreException($"unknown member '{id}'.");
        if (e.AllDay)
        {
            e.Start = e.Start.Date;
            e.End = e.End.Date <= e.Start ? e.Start.AddDays(1) : e.End.Date;
        }
        if (e.End <= e.Start) throw new StoreException("invalid range: the event must end after it starts.");
        e.RemindMinutes = e.RemindMinutes.Distinct().OrderByDescending(m => m).ToList();
        if (e.RemindMinutes.Count > MaxReminders) throw new StoreException($"An event can have at most {MaxReminders} reminders.");
        // Minutes before the start; an all-day event can also remind on the day itself (negative: after midnight).
        foreach (var m in e.RemindMinutes)
            if (m > MaxRemindMinutes || m < (e.AllDay ? -(24 * 60 - 1) : 0))
                throw new StoreException("A reminder must be between the start and two weeks before it (an all-day event can also remind during the day).");
        if (e.Recurrence is not null)
        {
            e.Recurrence = e.Recurrence.Trim();
            if (e.Recurrence.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase)) e.Recurrence = e.Recurrence[6..];
            if (e.Recurrence.Length == 0) e.Recurrence = null;
            else RecurrenceRule.Parse(e.Recurrence);
        }
        if (e.Kind == EventKind.Care)
        {
            var roles = e.Members.Select(id => _members[id].Role).ToList();
            if (!roles.Contains(Role.Child)) throw new StoreException("A care event must list at least one child.");
            if (!roles.Any(r => r is Role.Adult or Role.Caregiver)) throw new StoreException("A care event must list an adult or caregiver who is looking after the children.");
        }
        foreach (var driver in new[] { e.DriverOut, e.DriverBack })
        {
            if (driver is null) continue;
            if (!_members.TryGetValue(driver, out var d)) throw new StoreException($"unknown member '{driver}' (driver).");
            if (!d.CanDrive) throw new StoreException($"{d.Name} can't drive, so can't be the driver.");
        }
        if (e.PlaceId is not null && !_places.ContainsKey(e.PlaceId)) throw new StoreException($"Unknown place '{e.PlaceId}'.");
        if (e.TravelIn is < 0 || e.TravelOut is < 0) throw new StoreException("Travel time can't be negative.");
        e.Category = string.IsNullOrWhiteSpace(e.Category) ? null : e.Category.Trim().ToLowerInvariant();
        e.Checklist = e.Checklist.Where(i => !string.IsNullOrWhiteSpace(i.Text)).ToList();
        if (e.Checklist.Count > 40) throw new StoreException("A checklist can have at most 40 items.");
        var ids = new HashSet<string>();
        foreach (var i in e.Checklist)
        {
            i.Text = i.Text.Trim();
            if (i.Text.Length > 120) throw new StoreException("A checklist item can be at most 120 characters.");
            i.Leg = i.Leg?.Trim().ToLowerInvariant() is ChecklistItem.Back or "return" or "after" ? ChecklistItem.Back : ChecklistItem.Out;
            if (string.IsNullOrWhiteSpace(i.Id) || !ids.Add(i.Id)) { i.Id = RandomId("c_"); ids.Add(i.Id); }
        }
        // Ticks for items that are gone go too.
        e.Checked = e.Checked.Where(k => ids.Contains(k[(k.LastIndexOf('/') + 1)..])).Distinct().ToList();
    }

    /// <summary>
    /// Ticks or unticks a checklist item for one occurrence (a repeating event keeps ticks per occurrence; ticks
    /// more than 30 days old are dropped).
    /// </summary>
    public CalendarEvent TickChecklist(string occurrenceId, string itemId, bool done, Actor actor)
    {
        CalendarEvent updated;
        lock (_gate)
        {
            var (eventId, occStart) = Occurrence.ParseId(occurrenceId);
            if (!_events.TryGetValue(eventId, out var current)) throw new StoreException($"Unknown event '{eventId}'.");
            var item = current.Checklist.FirstOrDefault(i => i.Id == itemId) ?? throw new StoreException("That isn't on the checklist any more.");
            var occ = new Occurrence(occurrenceId, current, occStart ?? current.Start, (occStart ?? current.Start) + current.Duration);
            var key = occ.CheckKey(itemId);
            updated = Json.Clone(current);
            var cutoff = $"{Clock.Now.AddDays(-30):yyyyMMddTHHmm}";
            updated.Checked = updated.Checked.Where(k => k != key && (!k.Contains('/') || string.CompareOrdinal(k, cutoff) >= 0)).ToList();
            if (done) updated.Checked.Add(key);
            _events[updated.Id] = updated;
            Put("event", updated.Id, updated);
            Log(actor, "event", updated.Id, "update", $"{(done ? "Ticked" : "Unticked")} '{item.Text}' for '{updated.Title}'", current, updated);
        }
        Raise("event");
        return Json.Clone(updated);
    }

    public CalendarEvent CreateEvent(CalendarEvent draft, Actor actor)
    {
        CalendarEvent saved;
        lock (_gate)
        {
            saved = Json.Clone(draft);
            ValidateEventLocked(saved);
            saved.Id = string.IsNullOrEmpty(saved.Id) || _events.ContainsKey(saved.Id) ? RandomId("e_") : saved.Id;
            saved.CreatedAt = saved.UpdatedAt = Clock.Now;
            if (actor == Actor.Assistant && saved.Source == "manual") saved.Source = "assistant";
            _events[saved.Id] = saved;
            Put("event", saved.Id, saved);
            Log(actor, "event", saved.Id, "create", $"Added '{saved.Title}' on {saved.Start:ddd d MMM}{MemberNames(saved)}", null, saved);
        }
        Raise("event");
        return Json.Clone(saved);
    }

    private string MemberNames(CalendarEvent e) =>
        " (" + string.Join(", ", e.Members.Select(id => _members.TryGetValue(id, out var m) ? m.Name : id)) + ")";

    private static readonly HashSet<string> ProtectedFields = ["id", "createdAt", "updatedAt", "parentId", "originalStart", "exDates", "source", "checked"];

    /// <summary>Applies a JSON patch of event fields (camelCase or snake_case keys) to a copy of the event.</summary>
    public static CalendarEvent ApplyPatch(CalendarEvent e, JsonObject patch)
    {
        var node = JsonSerializer.SerializeToNode(e, Json.Web)!.AsObject();
        foreach (var (key, value) in patch)
        {
            var camel = Json.ToCamel(key);
            if (ProtectedFields.Contains(camel)) continue;
            node[camel] = value?.DeepClone();
        }
        try
        {
            return node.Deserialize<CalendarEvent>(Json.Web)!;
        }
        catch (JsonException ex)
        {
            throw new StoreException($"Bad event change: {ex.Message}");
        }
    }

    /// <summary>
    /// Changes an occurrence or its series. Scope "occurrence" turns one occurrence of a series into its own
    /// exception event; "following" splits the series at this occurrence; "series" changes the whole series.
    /// </summary>
    public CalendarEvent UpdateEvent(string occurrenceId, string scope, JsonObject patch, Actor actor)
    {
        CalendarEvent result;
        lock (_gate)
        {
            var (eventId, occStart) = Occurrence.ParseId(occurrenceId);
            if (!_events.TryGetValue(eventId, out var current)) throw new StoreException($"Unknown event '{eventId}'.");
            var now = Clock.Now;

            if (current.Recurrence is null || occStart is null || scope == "series")
            {
                var updated = ApplyPatch(current, patch);
                ValidateEventLocked(updated);
                updated.UpdatedAt = now;
                _events[updated.Id] = updated;
                Put("event", updated.Id, updated);
                Log(actor, "event", updated.Id, "update", $"Changed '{updated.Title}'{(current.Recurrence is null ? "" : " (whole series)")}", current, updated);
                result = updated;
            }
            else if (scope == "following")
            {
                var occEnd = occStart.Value + current.Duration;
                var tail = Json.Clone(current);
                tail.Id = RandomId("e_");
                tail.Start = occStart.Value;
                tail.End = occEnd;
                tail.Recurrence = RecurrenceRule.WithoutCount(current.Recurrence);
                tail.ExDates = current.ExDates.Where(d => d >= occStart.Value).ToList();
                tail = ApplyPatch(tail, patch);
                ValidateEventLocked(tail);
                tail.CreatedAt = tail.UpdatedAt = now;

                var head = Json.Clone(current);
                head.Recurrence = RecurrenceRule.WithUntil(current.Recurrence, occStart.Value);
                head.ExDates = current.ExDates.Where(d => d < occStart.Value).ToList();
                head.UpdatedAt = now;

                _events[head.Id] = head;
                _events[tail.Id] = tail;
                Put("event", head.Id, head);
                Put("event", tail.Id, tail);
                Log(actor, "event", head.Id, "update", $"Ended '{head.Title}' before {occStart:ddd d MMM}", current, head);
                Log(actor, "event", tail.Id, "create", $"Changed '{tail.Title}' from {occStart:ddd d MMM} on", null, tail);
                result = tail;
            }
            else
            {
                if (!RecurrenceRule.Expand(current, occStart.Value, occStart.Value.AddMinutes(1)).Any(o => o.Start == occStart.Value))
                    throw new StoreException($"'{current.Title}' has no occurrence at {occStart:yyyy-MM-dd HH:mm}.");
                var single = Json.Clone(current);
                single.Id = RandomId("e_");
                single.Recurrence = null;
                single.ExDates = [];
                single.ParentId = current.Id;
                single.OriginalStart = occStart.Value;
                single.Start = occStart.Value;
                single.End = occStart.Value + current.Duration;
                single = ApplyPatch(single, patch);
                ValidateEventLocked(single);
                single.CreatedAt = single.UpdatedAt = now;

                var parent = Json.Clone(current);
                parent.ExDates.Add(occStart.Value);
                parent.UpdatedAt = now;

                _events[parent.Id] = parent;
                _events[single.Id] = single;
                Put("event", parent.Id, parent);
                Put("event", single.Id, single);
                Log(actor, "event", parent.Id, "update", $"Made an exception to '{parent.Title}' on {occStart:ddd d MMM}", current, parent);
                Log(actor, "event", single.Id, "create", $"Changed '{single.Title}' on {single.Start:ddd d MMM} only", null, single);
                result = single;
            }
        }
        Raise("event");
        return Json.Clone(result);
    }

    /// <summary>Deletes an occurrence (cancels it in its series), the following occurrences, or the whole event/series.</summary>
    public void DeleteEvent(string occurrenceId, string scope, Actor actor)
    {
        lock (_gate)
        {
            var (eventId, occStart) = Occurrence.ParseId(occurrenceId);
            if (!_events.TryGetValue(eventId, out var current)) throw new StoreException($"Unknown event '{eventId}'.");
            if (current.Recurrence is not null && occStart is not null && scope != "series")
            {
                var updated = Json.Clone(current);
                if (scope == "following") updated.Recurrence = RecurrenceRule.WithUntil(current.Recurrence, occStart.Value);
                else updated.ExDates.Add(occStart.Value);
                updated.UpdatedAt = Clock.Now;
                _events[updated.Id] = updated;
                Put("event", updated.Id, updated);
                Log(actor, "event", updated.Id, "update",
                    scope == "following" ? $"Ended '{current.Title}' before {occStart:ddd d MMM}" : $"Cancelled '{current.Title}' on {occStart:ddd d MMM}",
                    current, updated);
            }
            else
            {
                foreach (var child in _events.Values.Where(e => e.ParentId == eventId).ToList())
                {
                    _events.Remove(child.Id);
                    Remove("event", child.Id);
                    Log(actor, "event", child.Id, "delete", $"Deleted '{child.Title}' on {child.Start:ddd d MMM}", child, null);
                }
                _events.Remove(eventId);
                Remove("event", eventId);
                Log(actor, "event", eventId, "delete", $"Deleted '{current.Title}'{(current.Recurrence is null ? $" on {current.Start:ddd d MMM}" : " (whole series)")}", current, null);
            }
        }
        Raise("event");
    }

    // ------------------------------------------------------------------ accepted gaps

    public IReadOnlyList<AcceptedGap> AcceptedGaps { get { lock (_gate) return _gaps.Values.Select(Json.Clone).ToList(); } }

    public void ValidateGap(AcceptedGap gap)
    {
        lock (_gate)
        {
            if (gap.Children.Count == 0) throw new StoreException("An accepted gap must name the children.");
            foreach (var c in gap.Children)
                if (!_members.TryGetValue(c, out var m) || m.Role != Role.Child) throw new StoreException($"'{c}' is not a child in this household.");
            if (gap.End <= gap.Start) throw new StoreException("invalid range: the gap must end after it starts.");
            if (string.IsNullOrWhiteSpace(gap.Note)) throw new StoreException("Say why the gap is fine (a short note).");
        }
    }

    public AcceptedGap AcceptGap(AcceptedGap gap, Actor actor)
    {
        ValidateGap(gap);
        lock (_gate)
        {
            gap = Json.Clone(gap);
            gap.Id = RandomId("g_");
            _gaps[gap.Id] = gap;
            Put("gap", gap.Id, gap);
            Log(actor, "gap", gap.Id, "create", $"Accepted a care gap {TimeText.DayRange(gap.Start, gap.End)}: {gap.Note}", null, gap);
        }
        Raise("gap");
        return Json.Clone(gap);
    }

    public void DeleteGap(string id, Actor actor)
    {
        lock (_gate)
        {
            if (!_gaps.Remove(id, out var g)) throw new StoreException($"Unknown accepted gap '{id}'.");
            Remove("gap", id);
            Log(actor, "gap", id, "delete", $"Reopened the care gap {TimeText.DayRange(g.Start, g.End)}", g, null);
        }
        Raise("gap");
    }

    // ------------------------------------------------------------------ accepted conflicts

    public IReadOnlyList<AcceptedProblem> AcceptedProblems { get { lock (_gate) return _accepted.Values.Select(Json.Clone).ToList(); } }

    public AcceptedProblem AcceptProblem(AcceptedProblem a, Actor actor)
    {
        lock (_gate)
        {
            if (a.Kind is not ("overlap" or "travel_infeasible" or "caregiver_overlap" or "ride_gap"))
                throw new StoreException("Only overlaps, travel and ride problems can be marked fine here; care gaps have their own accept.");
            a = Json.Clone(a);
            a.EventIds = a.EventIds.Distinct().Order().ToList();
            if (a.EventIds.Count == 0) throw new StoreException("Say which events the problem is about.");
            foreach (var id in a.EventIds)
                if (!_events.ContainsKey(id)) throw new StoreException($"Unknown event '{id}'.");
            if (string.IsNullOrWhiteSpace(a.Note)) throw new StoreException("Say why it's fine (a short note).");
            a.Note = a.Note.Trim();
            a.Id = RandomId("a_");
            _accepted[a.Id] = a;
            Put("accepted", a.Id, a);
            Log(actor, "accepted", a.Id, "create", $"Marked fine ({a.Kind}{(a.Date is { } d ? $", {d:ddd d MMM}" : ", every time")}): {a.Note}", null, a);
        }
        Raise("accepted");
        return Json.Clone(a);
    }

    public void DeleteAcceptedProblem(string id, Actor actor)
    {
        lock (_gate)
        {
            if (!_accepted.Remove(id, out var a)) throw new StoreException($"Unknown accepted problem '{id}'.");
            Remove("accepted", id);
            Log(actor, "accepted", id, "delete", $"Reopened a {a.Kind} problem: {a.Note}", a, null);
        }
        Raise("accepted");
    }

    // ------------------------------------------------------------------ holidays

    public IReadOnlyList<Holiday> Holidays { get { lock (_gate) return _holidays.Values.OrderBy(h => h.Start).Select(Json.Clone).ToList(); } }

    public Holiday? GetHoliday(string id) { lock (_gate) return _holidays.TryGetValue(id, out var h) ? Json.Clone(h) : null; }

    public void ValidateHoliday(Holiday h)
    {
        lock (_gate)
        {
            if ((h.StartTime is null) != (h.EndTime is null)) throw new StoreException("Part of a day off needs both a start and an end time.");
            h.Name = h.IsPartial ? Holiday.OffName : h.Name.Trim();
            if (h.Name.Length == 0) throw new StoreException("A holiday needs a name.");
            if (h.End == default) h.End = h.Start;
            if (h.End < h.Start) throw new StoreException("A holiday must end on or after its first day.");
            if (h.End.DayNumber - h.Start.DayNumber > 120) throw new StoreException("A holiday can be at most 120 days long.");
            if (h.IsPartial)
            {
                if (h.End != h.Start) throw new StoreException("Part of a day off is on one day: give the same first and last day.");
                if (h.EndTime <= h.StartTime) throw new StoreException("Time off must end after it starts.");
            }
            h.Off = h.Off.Distinct().ToList();
            foreach (var id in h.Off)
                if (!_members.ContainsKey(id)) throw new StoreException($"Unknown member '{id}'.");
        }
    }

    public Holiday SaveHoliday(Holiday holiday, Actor actor)
    {
        ValidateHoliday(holiday);
        Holiday saved;
        lock (_gate)
        {
            var isNew = string.IsNullOrEmpty(holiday.Id) || !_holidays.ContainsKey(holiday.Id);
            if (string.IsNullOrEmpty(holiday.Id)) holiday.Id = RandomId("h_");
            _holidays.TryGetValue(holiday.Id, out var before);
            saved = Json.Clone(holiday);
            _holidays[saved.Id] = saved;
            Put("holiday", saved.Id, saved);
            var what = saved.IsPartial ? $"time off for {OffNames(saved)}, {saved.WhenText()}" : $"holiday {saved.Name}, {saved.WhenText()}";
            Log(actor, "holiday", saved.Id, isNew ? "create" : "update", $"{(isNew ? "Added" : "Updated")} {what}", before, saved);
        }
        Raise("holiday");
        return Json.Clone(saved);
    }

    public void DeleteHoliday(string id, Actor actor)
    {
        lock (_gate)
        {
            if (!_holidays.Remove(id, out var h)) throw new StoreException($"Unknown holiday '{id}'.");
            Remove("holiday", id);
            Log(actor, "holiday", id, "delete", h.IsPartial ? $"Removed time off for {OffNames(h)}, {h.WhenText()}" : $"Removed holiday {h.Name}", h, null);
        }
        Raise("holiday");
    }

    private string OffNames(Holiday h) =>
        h.Off.Count == 0 ? "nobody" : string.Join(", ", h.Off.Select(id => _members.TryGetValue(id, out var m) ? m.Name : id));

    // ------------------------------------------------------------------ proposals (no change log; their outcomes are logged)

    public IReadOnlyList<Proposal> Proposals { get { lock (_gate) return _proposals.Values.OrderBy(p => p.CreatedAt).Select(Json.Clone).ToList(); } }

    public Proposal? GetProposal(string id) { lock (_gate) return _proposals.TryGetValue(id, out var p) ? Json.Clone(p) : null; }

    public void SaveProposals(IEnumerable<Proposal> proposals)
    {
        lock (_gate)
        {
            foreach (var p in proposals)
            {
                var copy = Json.Clone(p);
                _proposals[copy.Id] = copy;
                Put("proposal", copy.Id, copy);
            }
        }
        Raise("proposal");
    }

    // ------------------------------------------------------------------ change log

    public IReadOnlyList<ChangeEntry> Changes(DateTime? from = null, DateTime? to = null, Actor? actor = null, string? entityId = null, int limit = 200)
    {
        lock (_gate)
        {
            var list = new List<ChangeEntry>();
            foreach (var c in _db.ChangesNewestFirst())
            {
                if (list.Count >= limit) break;
                if (from is not null && c.At < from) break;
                if (to is not null && c.At >= to) continue;
                if (actor is not null && c.Actor != actor) continue;
                if (entityId is not null && c.EntityId != entityId) continue;
                list.Add(c);
            }
            return list;
        }
    }

    private ChangeEntry GetChange(long seq) => _db.GetChange(seq) ?? throw new StoreException($"Unknown change #{seq}.");

    /// <summary>Reverts one change by restoring its "before" state. The undo is itself logged.</summary>
    public void Undo(long seq, Actor actor)
    {
        string entity;
        lock (_gate)
        {
            var c = GetChange(seq);
            if (c.Undone) throw new StoreException("That change was already undone.");
            if (c.Action == "undo") throw new StoreException("Undo the original change instead.");
            entity = c.Entity;
            switch (c.Entity)
            {
                case "event": Restore(_events, "event", c, actor); break;
                case "member": Restore(_members, "member", c, actor); break;
                case "place": Restore(_places, "place", c, actor); break;
                case "gap": Restore(_gaps, "gap", c, actor); break;
                case "holiday": Restore(_holidays, "holiday", c, actor); break;
                case "accepted": Restore(_accepted, "accepted", c, actor); break;
                case "notes":
                    var before = c.Before is null ? "" : JsonSerializer.Deserialize<string>(c.Before) ?? "";
                    var now = _notes;
                    _notes = before;
                    Put("notes", "notes", before);
                    Log(actor, "notes", "notes", "undo", $"Undid: {c.Summary}", JsonSerializer.Serialize(now), JsonSerializer.Serialize(before));
                    break;
                case "settings":
                    if (c.Before is null) throw new StoreException("Nothing to restore.");
                    var current = _settings;
                    _settings = Json.Deserialize<HouseholdSettings>(c.Before);
                    Put("settings", "settings", _settings);
                    Log(actor, "settings", "settings", "undo", $"Undid: {c.Summary}", current, _settings);
                    break;
                default: throw new StoreException($"Can't undo {c.Entity} changes.");
            }
            c.Undone = true;
            UpdateChange(c);
        }
        Raise(entity);
    }

    /// <summary>Undoes these changes, newest first, skipping any already undone.</summary>
    public void UndoAll(IEnumerable<long> seqs, Actor actor)
    {
        foreach (var seq in seqs.OrderByDescending(s => s))
            if (!GetChange(seq).Undone) Undo(seq, actor);
    }

    private void Restore<T>(Dictionary<string, T> map, string kind, ChangeEntry c, Actor actor) where T : class
    {
        map.TryGetValue(c.EntityId, out var current);
        if (c.Before is null)
        {
            if (current is null) throw new StoreException("It no longer exists.");
            if (kind == "member" && _events.Values.Any(e => e.Members.Contains(c.EntityId))) throw new StoreException("That member is on events now; remove them from the events first.");
            map.Remove(c.EntityId);
            Remove(kind, c.EntityId);
        }
        else
        {
            var restored = Json.Deserialize<T>(c.Before);
            if (restored is CalendarEvent e)
            {
                foreach (var id in e.Members.Where(id => !_members.ContainsKey(id)))
                    throw new StoreException($"Can't restore: member '{id}' no longer exists.");
            }
            map[c.EntityId] = restored;
            Put(kind, c.EntityId, restored);
        }
        Log(actor, kind, c.EntityId, "undo", $"Undid: {c.Summary}", current, c.Before is null ? null : map[c.EntityId]);
    }
}
