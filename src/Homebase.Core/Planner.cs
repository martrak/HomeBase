namespace Homebase.Core;

public readonly record struct Span(DateTime Start, DateTime End)
{
    public bool Overlaps(Span o) => Start < o.End && o.Start < End;
    public TimeSpan Length => End - Start;
}

public static class Spans
{
    public static List<Span> Union(IEnumerable<Span> spans)
    {
        var sorted = spans.Where(s => s.End > s.Start).OrderBy(s => s.Start).ToList();
        var result = new List<Span>();
        foreach (var s in sorted)
        {
            if (result.Count > 0 && s.Start <= result[^1].End)
                result[^1] = result[^1] with { End = s.End > result[^1].End ? s.End : result[^1].End };
            else result.Add(s);
        }
        return result;
    }

    public static List<Span> Complement(IEnumerable<Span> spans, DateTime from, DateTime to)
    {
        var result = new List<Span>();
        var cursor = from;
        foreach (var s in Union(spans))
        {
            if (s.End <= from) continue;
            if (s.Start >= to) break;
            if (s.Start > cursor) result.Add(new Span(cursor, s.Start));
            if (s.End > cursor) cursor = s.End;
        }
        if (cursor < to) result.Add(new Span(cursor, to));
        return result;
    }

    public static List<Span> Subtract(IEnumerable<Span> a, IEnumerable<Span> b)
    {
        var minus = Union(b);
        var result = new List<Span>();
        foreach (var s in Union(a))
            result.AddRange(Complement(minus, s.Start, s.End));
        return result;
    }

    public static List<Span> Intersect(IEnumerable<Span> a, IEnumerable<Span> b)
    {
        var bb = Union(b);
        var result = new List<Span>();
        foreach (var x in Union(a))
            foreach (var y in bb)
            {
                var s = x.Start > y.Start ? x.Start : y.Start;
                var e = x.End < y.End ? x.End : y.End;
                if (e > s) result.Add(new Span(s, e));
            }
        return Union(result);
    }
}

public sealed class Problem
{
    /// <summary>overlap, travel_infeasible, care_gap, ride_gap, caregiver_overlap</summary>
    public string Kind { get; set; } = "";
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public List<string> Members { get; set; } = [];
    public List<string> Children { get; set; } = [];
    /// <summary>The events involved, or for a gap the events that cause it.</summary>
    public List<string> OccurrenceIds { get; set; } = [];
    public string Message { get; set; } = "";
    public bool Resolved { get; set; }
    public string? ResolutionNote { get; set; }
    public string? AcceptedGapId { get; set; }
    /// <summary>Overlaps, travel and ride problems marked fine: the acceptance to remove to reopen it.</summary>
    public string? AcceptedProblemId { get; set; }
    /// <summary>Overlaps, travel and ride problems: the event (series) IDs involved, for marking it fine.</summary>
    public List<string> EventIds { get; set; } = [];
    /// <summary>Ride gaps: "out" (drop-off) or "back" (pick-up).</summary>
    public string? Leg { get; set; }
    /// <summary>Care gaps: each caregiver, and whether they're free for the whole gap or what they're busy with.</summary>
    public List<CaregiverStatus> Caregivers { get; set; } = [];
    /// <summary>
    /// On a pending proposal's problem: another pending proposal that takes care of it if both are accepted (a sitter
    /// for the gap the event opens). Worked out each time proposals are listed, so it goes away with that proposal.
    /// </summary>
    public string? CoveredById { get; set; }
    public string? CoveredBy { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string Key => $"{Kind}|{Start:O}|{End:O}|{string.Join(",", Members.Order())}|{string.Join(",", Children.Order())}|{Leg}|{Resolved}";
}

/// <summary>Whether a caregiver could take a care gap: free for all of it, or busy (with what, if their calendar says).</summary>
public sealed record CaregiverStatus(string Id, bool Free, string? BusyWith);

public sealed record TravelEstimate(int? Minutes, string Source);

/// <summary>A member's presence at one occurrence, including travel there and back.</summary>
public sealed record TimelineEntry(Occurrence Occurrence, DateTime BusyStart, DateTime BusyEnd, int TravelIn, int TravelOut, bool TravelUnknown, string? FromPlaceId);

public sealed record FreeSlot(DateTime Start, DateTime End)
{
    public int Minutes => (int)(End - Start).TotalMinutes;
}

public sealed record CoverageSegment(string Child, DateTime Start, DateTime End, List<string> CoveredBy, bool Gap);

public sealed record ImportantDate(DateTime Date, string Title, string Kind, List<string> Members, string? OccurrenceId, int DaysAway, int? Age);

/// <summary>
/// Deterministic queries over a snapshot of the calendar for one time range: busy windows with travel,
/// free time, conflicts, care gaps, ride gaps and coverage. Claude never guesses these; it calls tools
/// backed by this class.
/// </summary>
public sealed class Planner
{
    private readonly Dictionary<string, Member> _members;
    private readonly Dictionary<string, Place> _places;
    private readonly HouseholdSettings _settings;
    private readonly List<AcceptedGap> _gaps;
    private readonly List<Holiday> _holidays;
    private readonly List<AcceptedProblem> _accepted;
    private readonly List<Occurrence> _occurrences;
    private readonly Dictionary<string, List<TimelineEntry>> _timelines = [];
    private readonly string _homeId;

    public DateTime From { get; }
    public DateTime To { get; }
    public IReadOnlyList<Occurrence> Occurrences => _occurrences;
    public IReadOnlyList<Holiday> Holidays => _holidays;

    public Planner(IEnumerable<Member> members, IEnumerable<Place> places, HouseholdSettings settings,
        IEnumerable<CalendarEvent> events, IEnumerable<AcceptedGap> gaps, DateTime from, DateTime to,
        IEnumerable<Holiday>? holidays = null, IEnumerable<AcceptedProblem>? accepted = null)
    {
        _holidays = holidays?.ToList() ?? [];
        _accepted = accepted?.ToList() ?? [];
        _members = members.ToDictionary(m => m.Id);
        _places = places.ToDictionary(p => p.Id);
        _settings = settings;
        _gaps = gaps.ToList();
        From = from;
        To = to;
        _homeId = _places.Values.FirstOrDefault(p => p.IsHome)?.Id ?? "home";
        // Pad so travel and overnight spans at the edges are seen.
        _occurrences = CalendarStore.Expand(events, from.AddDays(-1), to.AddDays(1)).ToList();
    }

    /// <summary>The longest span a free-time search covers: every occurrence in it is worked out.</summary>
    public static readonly TimeSpan MaxFreeTimeSpan = TimeSpan.FromDays(366);

    /// <summary>A free-time search runs forward over at most a year.</summary>
    public static void CheckFreeTimeRange(DateTime from, DateTime to)
    {
        if (to <= from) throw new StoreException("The end of the search must be after its start.");
        if (to - from > MaxFreeTimeSpan) throw new StoreException("Search at most a year for free time.");
    }

    public static Planner For(CalendarStore store, DateTime from, DateTime to, IEnumerable<CalendarEvent>? eventsOverride = null) =>
        new(store.Members, store.Places, store.Settings, eventsOverride ?? store.Events, store.AcceptedGaps, from, to, store.Holidays, store.AcceptedProblems);

    // ------------------------------------------------------------------ holidays

    /// <summary>The holiday that has this member off on this day (all of it or part of it), if any.</summary>
    public Holiday? OffOn(string memberId, DateTime day) => _holidays.FirstOrDefault(h => h.Covers(day) && h.Off.Contains(memberId));

    /// <summary>
    /// The member is off for this occurrence: a whole day off on the day it starts, or a part-day off (a couple of
    /// hours of PTO) that overlaps it.
    /// </summary>
    private bool OffDuring(string memberId, Occurrence o) => _holidays.Any(h => h.Off.Contains(memberId) && Overlaps(h, o));

    /// <summary>The member's time off on this day: whole days, or part-day windows.</summary>
    private List<Span> OffSpans(string memberId, DateTime day) => _holidays
        .Where(h => h.Off.Contains(memberId)).Select(h => h.WindowOn(day)).OfType<(DateTime Start, DateTime End)>()
        .Select(w => new Span(w.Start, w.End)).ToList();

    /// <summary>
    /// A child who is off skips their repeating supervised events (school, after-school club) that day; an adult
    /// who is off skips their repeating work events (category "work": standing meetings, shifts). One-off events
    /// (a party, a match, a meeting booked for that day) still happen.
    /// </summary>
    public bool SkippedFor(Occurrence o, string memberId) =>
        (IsChild(memberId) && SupervisedSkip(o, memberId)) || (IsAdult(memberId) && WorkSkip(o, memberId)) || RideNotNeeded(o);

    private static bool Repeats(Occurrence o) => o.Event.Recurrence is not null || o.Event.ParentId is not null;

    private bool SupervisedSkip(Occurrence o, string childId) =>
        o.Event.Supervised && Repeats(o) && OffDuring(childId, o);

    private bool WorkSkip(Occurrence o, string adultId) =>
        o.Event.Category == "work" && Repeats(o) && OffDuring(adultId, o);

    private readonly Dictionary<string, bool> _rideNotNeeded = [];

    /// <summary>
    /// A drop-off or pick-up event (see <see cref="IsRideFor"/>) for something the children are skipping for a
    /// holiday isn't happening either, for anyone in it: no preschool, so no preschool pickup.
    /// </summary>
    private bool RideNotNeeded(Occurrence ride)
    {
        if (_holidays.Count == 0) return false;
        if (_rideNotNeeded.TryGetValue(ride.OccurrenceId, out var known)) return known;
        var result = _occurrences.Any(x => IsRideFor(ride, x)
            && x.Event.Members.Where(IsChild).Where(ride.Event.Members.Contains).All(k => SupervisedSkip(x, k)));
        _rideNotNeeded[ride.OccurrenceId] = result;
        return result;
    }

    /// <summary>Members of the occurrence who aren't doing it because of a holiday (children off, or a ride that isn't needed).</summary>
    public List<string> OffFor(Occurrence o) => o.Event.Members.Where(id => SkippedFor(o, id)).ToList();

    /// <summary>True when what takes the occurrence's members off is only part-day time off (labelled "off", not a holiday).</summary>
    public bool OffIsPartDay(Occurrence o)
    {
        var off = OffFor(o);
        var reasons = _holidays.Where(h => h.Off.Intersect(off).Any() && Overlaps(h, o)).ToList();
        return reasons.Count > 0 && reasons.All(h => h.IsPartial);
    }

    private static bool Overlaps(Holiday h, Occurrence o) =>
        h.IsPartial ? h.WindowOn(o.Start) is { } w && w.Start < o.End && o.Start < w.End : h.Covers(o.Start);

    public Member? Member(string id) => _members.GetValueOrDefault(id);

    private IEnumerable<Member> Adults => _members.Values.Where(m => m.Role == Role.Adult);
    private IEnumerable<Member> Children => _members.Values.Where(m => m.Role == Role.Child);

    private bool IsCarer(string? id) => id is not null && _members.TryGetValue(id, out var m) && m.Role is Role.Adult or Role.Caregiver;

    private string Name(string id) => _members.TryGetValue(id, out var m) ? m.Name : id;
    private string Names(IEnumerable<string> ids) => string.Join(", ", ids.Select(Name));

    // ------------------------------------------------------------------ travel

    public TravelEstimate Travel(string? fromPlaceId, string? toPlaceId)
    {
        fromPlaceId ??= _homeId;
        if (toPlaceId is null) return new(null, "unknown");
        if (fromPlaceId == toPlaceId) return new(0, "manual");
        _places.TryGetValue(fromPlaceId, out var from);
        _places.TryGetValue(toPlaceId, out var to);
        if (from is null || to is null) return new(null, "unknown");
        if (from.IsHome && to.TravelFromHome is int a) return new(a, "manual");
        if (to.IsHome && from.TravelFromHome is int b) return new(b, "manual");
        if (from.TravelTo.TryGetValue(to.Id, out var c)) return new(c, "cached");
        if (to.TravelTo.TryGetValue(from.Id, out var d)) return new(d, "cached");
        return new(null, "unknown");
    }

    private static string? PlaceOf(CalendarEvent e) => e.PlaceId;

    private bool IsHome(CalendarEvent e) => e.PlaceId == _homeId;

    /// <summary>
    /// Timed events always count. All-day events count when marked busy; older ones without the mark follow the
    /// household's AllDayIsBusy setting. Where the event is plays no part.
    /// </summary>
    public bool CountsAsBusy(Occurrence o) => !o.Event.AllDay || (o.Event.Busy ?? _settings.AllDayIsBusy);

    /// <summary>The member's timed occurrences with busy windows (travel included), in start order.</summary>
    public List<TimelineEntry> Timeline(string memberId)
    {
        if (_timelines.TryGetValue(memberId, out var cached)) return cached;
        var occs = _occurrences.Where(o => o.Event.Members.Contains(memberId) && CountsAsBusy(o) && !SkippedFor(o, memberId)).OrderBy(o => o.Start).ToList();
        var window = TimeSpan.FromMinutes(_settings.PreviousLocationWindowMinutes);
        var buffer = _settings.TravelBufferMinutes;
        var list = new List<TimelineEntry>();
        for (var i = 0; i < occs.Count; i++)
        {
            var o = occs[i];
            var e = o.Event;
            int tin = 0, tout = 0;
            var unknown = false;
            string? fromPlace = null;
            // All-day events already span the whole day: no travel padding around midnight.
            if (e.HasLocation && !IsHome(e) && !e.AllDay)
            {
                var prev = occs.Take(i).LastOrDefault(p => p.Event.HasLocation && !p.Event.AllDay && p.End <= o.Start && o.Start - p.End <= window);
                var next = occs.Skip(i + 1).FirstOrDefault(n => n.Event.HasLocation && !n.Event.AllDay && n.Start >= o.End && n.Start - o.End <= window);
                fromPlace = prev is null ? _homeId : PlaceOf(prev.Event);
                if (e.TravelIn is int manualIn) tin = manualIn;
                else
                {
                    var est = prev is not null && prev.Event.PlaceId is null ? new TravelEstimate(null, "unknown") : Travel(fromPlace, e.PlaceId);
                    if (est.Minutes is int m) tin = m + (m > 0 ? buffer : 0); else unknown = true;
                }
                // The trip to the next event is counted once, as that event's travel in.
                if (next is null)
                {
                    if (e.TravelOut is int manualOut) tout = manualOut;
                    else
                    {
                        var est = Travel(e.PlaceId, _homeId);
                        if (est.Minutes is int m) tout = m + (m > 0 ? buffer : 0); else unknown = true;
                    }
                }
            }
            // No location, but travel typed in by hand ("20 min each way"): use it as given.
            else if (!e.HasLocation && !e.AllDay)
            {
                tin = e.TravelIn ?? 0;
                tout = e.TravelOut ?? 0;
            }
            list.Add(new TimelineEntry(o, o.Start.AddMinutes(-tin), o.End.AddMinutes(tout), tin, tout, unknown, fromPlace));
        }
        _timelines[memberId] = list;
        return list;
    }

    /// <summary>Travel for an occurrence as the calendar shows it ("leave by"), from its first member's point of view.</summary>
    public TimelineEntry? TravelFor(Occurrence o)
    {
        foreach (var id in o.Event.Members)
        {
            var entry = Timeline(id).FirstOrDefault(t => t.Occurrence.OccurrenceId == o.OccurrenceId);
            if (entry is not null) return entry;
        }
        return null;
    }

    private (int In, int Out) RideTimes(Occurrence o)
    {
        var child = o.Event.Members.FirstOrDefault(id => _members.TryGetValue(id, out var m) && m.Role == Role.Child);
        var entry = child is null ? null : Timeline(child).FirstOrDefault(t => t.Occurrence.OccurrenceId == o.OccurrenceId);
        if (entry is not null) return (entry.TravelIn, entry.TravelOut == 0 ? Travel(o.Event.PlaceId, _homeId).Minutes ?? 0 : entry.TravelOut);
        var est = Travel(_homeId, o.Event.PlaceId).Minutes ?? 0;
        return (est, est);
    }

    /// <summary>Drop-off and pick-up trips this member drives without attending the event.</summary>
    private IEnumerable<(Span Span, Occurrence Occurrence)> DriverTrips(string memberId)
    {
        foreach (var o in _occurrences)
        {
            if (o.Event.Members.Contains(memberId)) continue;
            var (tin, tout) = (-1, -1);
            if (o.Event.DriverOut == memberId)
            {
                (tin, tout) = RideTimes(o);
                yield return (new Span(o.Start.AddMinutes(-Math.Max(tin, 1)), o.Start.AddMinutes(tin)), o);
            }
            if (o.Event.DriverBack == memberId)
            {
                if (tout < 0) (_, tout) = RideTimes(o);
                yield return (new Span(o.End.AddMinutes(-tout), o.End.AddMinutes(Math.Max(tout, 1))), o);
            }
        }
    }

    private IEnumerable<Span> WorkSpans(Member m, bool skipFromHome = false)
    {
        if (m.WorkHours.Count == 0) yield break;
        for (var day = From.Date.AddDays(-1); day <= To.Date.AddDays(1); day = day.AddDays(1))
        {
            var spans = m.WorkHours.Where(w => w.Days.Contains(day.DayOfWeek) && !(skipFromHome && w.FromHome))
                .Select(w => new Span(day + w.Start.ToTimeSpan(), day + w.End.ToTimeSpan()));
            // Time off (a whole day, or a couple of hours of PTO) takes those hours out of the work day.
            var off = OffSpans(m.Id, day);
            foreach (var s in off.Count == 0 ? spans : Spans.Subtract(spans, off))
                yield return s;
        }
    }

    /// <summary>Everything that makes the member busy: events with travel, driving trips and work hours.</summary>
    /// <param name="skipFromHome">Leave out work-from-home hours (for a short drive that fits around them).</param>
    public List<Span> Busy(string memberId, string? excludeDriverTripsFor = null, string? excludeOccurrence = null, bool skipFromHome = false,
        IReadOnlySet<string>? alsoExclude = null)
    {
        if (!_members.TryGetValue(memberId, out var m)) return [];
        var spans = Timeline(memberId)
            .Where(t => t.Occurrence.OccurrenceId != excludeOccurrence && alsoExclude?.Contains(t.Occurrence.OccurrenceId) != true)
            .Select(t => new Span(t.BusyStart, t.BusyEnd));
        spans = spans.Concat(DriverTrips(memberId).Where(d => d.Occurrence.OccurrenceId != excludeDriverTripsFor).Select(d => d.Span));
        spans = spans.Concat(WorkSpans(m, skipFromHome));
        return Spans.Union(spans);
    }

    private IEnumerable<string> CausesWithin(Span gap, IEnumerable<string> adultIds)
    {
        foreach (var a in adultIds)
            foreach (var t in Timeline(a).Where(t => new Span(t.BusyStart, t.BusyEnd).Overlaps(gap)))
                yield return t.Occurrence.OccurrenceId;
    }

    // ------------------------------------------------------------------ free time

    public List<FreeSlot> FreeTime(IReadOnlyCollection<string> memberIds, TimeSpan minDuration, TimeOnly? withinStart = null, TimeOnly? withinEnd = null)
    {
        foreach (var id in memberIds)
            if (!_members.ContainsKey(id)) throw new StoreException($"unknown member '{id}'.");
        var busy = Spans.Union(memberIds.SelectMany(id => Busy(id)));
        var startTime = withinStart ?? _settings.WakingStart;
        var endTime = withinEnd ?? _settings.WakingEnd;
        var slots = new List<FreeSlot>();
        for (var day = From.Date; day < To; day = day.AddDays(1))
        {
            var ws = day + startTime.ToTimeSpan();
            var we = endTime > startTime ? day + endTime.ToTimeSpan() : day.AddDays(1) + endTime.ToTimeSpan();
            if (ws < From) ws = From;
            if (we > To) we = To;
            if (we <= ws) continue;
            foreach (var s in Spans.Complement(busy, ws, we))
                if (s.Length >= minDuration) slots.Add(new FreeSlot(s.Start, s.End));
        }
        return slots;
    }

    // ------------------------------------------------------------------ coverage

    private sealed record CoverSource(Span Span, string Label);

    private List<CoverSource> CoverSources(Member child)
    {
        var sources = new List<CoverSource>();
        if (child.CanStayAlone)
        {
            sources.Add(new(new Span(From, To), "can stay alone"));
            return sources;
        }
        // While the child is at an event away from home, an adult who is free elsewhere isn't with them: only the
        // event itself (supervised, or an adult or caregiver in it) covers that time. The drives there and back
        // are still covered by whoever is free, or by the named driver.
        var away = Spans.Union(Timeline(child.Id)
            .Where(t => t.Occurrence.Event.HasLocation && !IsHome(t.Occurrence.Event) && !t.Occurrence.Event.AllDay)
            .Select(t => new Span(t.Occurrence.Start, t.Occurrence.End)));
        foreach (var a in Adults)
        {
            foreach (var free in Spans.Subtract(Spans.Complement(Busy(a.Id), From, To), away))
                sources.Add(new(free, a.Name));
            // Children at home ride along when the adult drives someone else's drop-off or pick-up
            // (unless the adult is busy with something else then, which the ride check reports).
            var otherBusy = Timeline(a.Id).Select(t => new Span(t.BusyStart, t.BusyEnd)).Concat(WorkSpans(a));
            var drives = Spans.Subtract(Spans.Union(DriverTrips(a.Id).Select(d => d.Span)), Spans.Union(otherBusy));
            foreach (var drive in Spans.Subtract(drives, away))
                sources.Add(new(drive, $"{a.Name} (driving, kids along)"));
        }
        foreach (var t in Timeline(child.Id))
        {
            var e = t.Occurrence.Event;
            var whole = new Span(t.BusyStart, t.BusyEnd);
            var carers = e.Members.Where(id => _members.TryGetValue(id, out var m) && m.Role is Role.Adult or Role.Caregiver).ToList();
            if (IsCarer(e.DriverOut) && t.BusyStart < t.Occurrence.Start)
                sources.Add(new(new Span(t.BusyStart, t.Occurrence.Start), $"{Name(e.DriverOut!)} driving"));
            if (IsCarer(e.DriverBack) && t.BusyEnd > t.Occurrence.End)
                sources.Add(new(new Span(t.Occurrence.End, t.BusyEnd), $"{Name(e.DriverBack!)} driving"));
            if (e.Kind == EventKind.Care && carers.Count > 0)
                sources.Add(new(new Span(t.Occurrence.Start, t.Occurrence.End), $"{Names(carers)} ({e.Title})"));
            else if (e.Supervised)
                sources.Add(new(whole, $"{e.Title} (supervised)"));
            // An adult or caregiver in the child's own event is with them there and on the way (as the ride check
            // already assumes), whether or not the event is marked kids along.
            else if (carers.Count > 0)
                sources.Add(new(whole, $"with {Names(carers)} at {e.Title}"));
        }
        // All-day supervised or care events (e.g. camp entered as all day) still cover the child.
        foreach (var o in _occurrences.Where(o => o.Event.AllDay && o.Event.Members.Contains(child.Id) && (o.Event.Supervised || o.Event.Kind == EventKind.Care) && !SkippedFor(o, child.Id)))
            sources.Add(new(new Span(o.Start, o.End), $"{o.Event.Title} (all day)"));
        return sources;
    }

    /// <summary>Care gaps per child, merged across children with the same times. Accepted gaps come back resolved.</summary>
    public List<Problem> CareGaps(IReadOnlyCollection<string>? children = null)
    {
        var perChild = new List<(string Child, Span Span, bool Resolved, AcceptedGap? Gap)>();
        foreach (var child in Children.Where(c => children is null || children.Contains(c.Id)))
        {
            if (child.CanStayAlone) continue;
            var covered = CoverSources(child).Select(s => s.Span);
            var gaps = Spans.Complement(covered, From, To).Where(g => g.Length >= TimeSpan.FromMinutes(1)).ToList();
            var accepted = _gaps.Where(g => g.Children.Contains(child.Id)).ToList();
            var acceptedSpans = accepted.Select(g => new Span(g.Start, g.End)).ToList();
            foreach (var open in Spans.Subtract(gaps, acceptedSpans)) perChild.Add((child.Id, open, false, null));
            foreach (var done in Spans.Intersect(gaps, acceptedSpans))
                perChild.Add((child.Id, done, true, accepted.First(a => new Span(a.Start, a.End).Overlaps(done))));
        }
        var adultIds = Adults.Select(a => a.Id).ToList();
        return perChild
            .GroupBy(g => (g.Span, g.Resolved, GapId: g.Gap?.Id))
            .Select(grp =>
            {
                var kids = grp.Select(g => g.Child).Order().ToList();
                var span = grp.Key.Span;
                var gap = grp.First().Gap;
                return new Problem
                {
                    Kind = "care_gap",
                    Start = span.Start,
                    End = span.End,
                    Children = kids,
                    Members = kids,
                    OccurrenceIds = CausesWithin(span, adultIds).Distinct().ToList(),
                    Message = $"No one with {Names(kids)} · {TimeText.Range(span.Start, span.End)}",
                    Resolved = grp.Key.Resolved,
                    ResolutionNote = gap?.Note,
                    AcceptedGapId = gap?.Id,
                    Caregivers = grp.Key.Resolved ? [] : CaregiverStatuses(span),
                };
            })
            .OrderBy(p => p.Start)
            .ToList();
    }

    /// <summary>Who among the caregivers could cover this span: anyone with nothing on their calendar then.</summary>
    private List<CaregiverStatus> CaregiverStatuses(Span span)
    {
        var list = new List<CaregiverStatus>();
        foreach (var c in _members.Values.Where(m => m.Role == Role.Caregiver).OrderBy(m => m.Name))
        {
            var events = Timeline(c.Id).Where(t => new Span(t.BusyStart, t.BusyEnd).Overlaps(span)).Select(t => t.Occurrence.Event.Title).Distinct().ToList();
            if (events.Count > 0) { list.Add(new(c.Id, false, string.Join(", ", events))); continue; }
            var busy = Busy(c.Id).Any(b => b.Overlaps(span));
            list.Add(new(c.Id, !busy, busy ? "busy" : null));
        }
        return list;
    }

    public List<CoverageSegment> Coverage(IReadOnlyCollection<string>? children = null)
    {
        var result = new List<CoverageSegment>();
        foreach (var child in Children.Where(c => children is null || children.Contains(c.Id)))
        {
            var sources = CoverSources(child).Select(s => s with { Span = new Span(s.Span.Start < From ? From : s.Span.Start, s.Span.End > To ? To : s.Span.End) })
                .Where(s => s.Span.End > s.Span.Start).ToList();
            var cuts = sources.SelectMany(s => new[] { s.Span.Start, s.Span.End }).Append(From).Append(To).Distinct().Order().ToList();
            CoverageSegment? current = null;
            for (var i = 0; i < cuts.Count - 1; i++)
            {
                var seg = new Span(cuts[i], cuts[i + 1]);
                var labels = sources.Where(s => s.Span.Start <= seg.Start && s.Span.End >= seg.End).Select(s => s.Label).Distinct().ToList();
                if (current is not null && current.CoveredBy.SequenceEqual(labels))
                {
                    current = current with { End = seg.End };
                    result[^1] = current;
                }
                else
                {
                    current = new CoverageSegment(child.Id, seg.Start, seg.End, labels, labels.Count == 0);
                    result.Add(current);
                }
            }
        }
        return result;
    }

    // ------------------------------------------------------------------ rides

    private bool IsChild(string id) => _members.TryGetValue(id, out var m) && m.Role == Role.Child;
    private bool IsAdult(string id) => _members.TryGetValue(id, out var m) && m.Role == Role.Adult;

    /// <summary>
    /// <paramref name="ride"/> is the drop-off or pick-up drive for <paramref name="o"/>: it has that leg's driver and
    /// one of o's children, and sits around o's start (drop-off) or end (pick-up). E.g. "Preschool pickup – Kristen,
    /// Benjamin &amp; Nolan" at 11:14–11:26 is Kristen's pick-up from preschool ending 11:20, not a clash with it.
    /// </summary>
    public bool IsRideFor(Occurrence ride, Occurrence o)
    {
        if (ride.OccurrenceId == o.OccurrenceId || o.Event.AllDay || ride.Event.AllDay) return false;
        var e = o.Event;
        if (!e.Members.Where(IsChild).Any(ride.Event.Members.Contains)) return false;
        // A rough trip length is enough to recognise the ride (and doesn't need timelines, which use this).
        var tin = e.TravelIn ?? Travel(_homeId, e.PlaceId).Minutes ?? 0;
        var tout = e.TravelOut ?? Travel(e.PlaceId, _homeId).Minutes ?? 0;
        var slackOut = TimeSpan.FromMinutes(Math.Max(tin, 15));
        var slackBack = TimeSpan.FromMinutes(Math.Max(tout, 15));
        var isOut = e.DriverOut is { } dOut && ride.Event.Members.Contains(dOut)
            && ride.End <= o.Start + slackOut && ride.End >= o.Start - slackOut;
        var isBack = e.DriverBack is { } dBack && ride.Event.Members.Contains(dBack)
            && ride.Start >= o.End - slackBack && ride.Start <= o.End + slackBack;
        return isOut || isBack;
    }

    /// <summary>
    /// Drop-off and pick-up problems for children's events that need a ride. Supervised events (school, camp,
    /// practice) need a named driver for each leg, so an unassigned leg is a problem even when someone is free;
    /// other events only flag a leg when nobody is free to drive it.
    /// </summary>
    public List<Problem> RideGaps()
    {
        var problems = new List<Problem>();
        foreach (var o in _occurrences.Where(o => o.Start < To && o.End > From && !o.Event.AllDay))
        {
            var e = o.Event;
            if (IsHome(e) || (!e.HasLocation && !e.Supervised)) continue;
            if ((e.Transport ?? Transport.NeedsRide) != Transport.NeedsRide) continue;
            var kids = e.Members.Where(id => _members.TryGetValue(id, out var m) && m.Role == Role.Child && !SkippedFor(o, id)).ToList();
            if (kids.Count == 0) continue;
            var goingAlong = e.Members.Any(id => _members.TryGetValue(id, out var m) && m.Role is Role.Adult or Role.Caregiver && m.CanDrive);
            if (goingAlong) continue;
            var (tin, tout) = RideTimes(o);
            CheckLeg(o, kids, "out", e.DriverOut, new Span(o.Start.AddMinutes(-Math.Max(tin, 1)), o.Start), e.Supervised, problems);
            CheckLeg(o, kids, "back", e.DriverBack, new Span(o.End, o.End.AddMinutes(Math.Max(tout, 1))), e.Supervised, problems);
        }
        return problems;
    }

    private void CheckLeg(Occurrence o, List<string> kids, string leg, string? driver, Span trip, bool driverRequired, List<Problem> problems)
    {
        var what = leg == "out" ? "drop-off" : "pick-up";
        // The driver goes there and back, so the time away is twice the one-way trip.
        var shortDrive = _settings.WfhDriveMinutes > 0 && trip.Length.TotalMinutes * 2 <= _settings.WfhDriveMinutes;
        if (driver is not null)
        {
            // An event with the driver and the child around this time is the drive itself, not something in its way.
            var rides = _occurrences.Where(r => r.Event.Members.Contains(driver) && IsRideFor(r, o)).Select(r => r.OccurrenceId).ToHashSet();
            if (!Busy(driver, excludeDriverTripsFor: o.OccurrenceId, skipFromHome: shortDrive, alsoExclude: rides).Any(b => b.Overlaps(trip))) return;
            problems.Add(new Problem
            {
                Kind = "ride_gap", Start = trip.Start, End = trip.End, Children = kids, Members = kids.Append(driver).ToList(),
                OccurrenceIds = [o.OccurrenceId], Leg = leg,
                Message = $"{Name(driver)} is driving {Names(kids)} ({what}, {o.Event.Title}) but is busy {TimeText.Range(trip.Start, trip.End)}",
            });
            return;
        }
        // Adults who drive are free whenever nothing's on their calendar. Caregivers aren't around by default, so a
        // caregiver who drives only counts while on a care event that spans the trip (e.g. Grandma has the kids).
        var drivers = _members.Values.Where(m => m.CanDrive && m.Role is Role.Adult or Role.Caregiver).ToList();
        var free = drivers.Where(d => d.Role == Role.Adult
            ? !Busy(d.Id, skipFromHome: shortDrive).Any(b => b.Overlaps(trip))
            : _occurrences.Any(c => c.Event.Kind == EventKind.Care && c.Event.Members.Contains(d.Id) && c.Start <= trip.Start && c.End >= trip.End)).ToList();
        if (free.Count > 0)
        {
            if (!driverRequired) return;
            problems.Add(new Problem
            {
                Kind = "ride_gap", Start = trip.Start, End = trip.End, Children = kids, Members = kids,
                OccurrenceIds = [o.OccurrenceId], Leg = leg,
                Message = $"No driver set for {Names(kids)} ({what}, {o.Event.Title}) {TimeText.Range(trip.Start, trip.End)}; free: {Names(free.Select(d => d.Id))}",
            });
            return;
        }
        problems.Add(new Problem
        {
            Kind = "ride_gap", Start = trip.Start, End = trip.End, Children = kids, Members = kids,
            OccurrenceIds = [o.OccurrenceId], Leg = leg,
            Message = drivers.Count == 0
                ? $"No driver for {Names(kids)} ({what}, {o.Event.Title}): nobody is marked as able to drive"
                : $"Nobody free to drive {Names(kids)} ({what}, {o.Event.Title}) {TimeText.Range(trip.Start, trip.End)}",
        });
    }

    // ------------------------------------------------------------------ conflicts

    public List<Problem> Overlaps()
    {
        var found = new Dictionary<(string, string, string), Problem>();
        // Friends' calendars aren't tracked: they're in the events they share with the family, not all of theirs.
        foreach (var member in _members.Values.Where(m => m.Role != Role.Friend))
        {
            var tl = Timeline(member.Id).Where(t => t.BusyEnd > From && t.BusyStart < To).ToList();
            for (var i = 0; i < tl.Count; i++)
                for (var j = i + 1; j < tl.Count; j++)
                {
                    var a = tl[i];
                    var b = tl[j];
                    if (b.Occurrence.Start >= a.Occurrence.End && b.BusyStart >= a.BusyEnd) break;
                    // A child's pick-up drive overlapping the end of preschool is the pick-up, not a clash.
                    if (IsRideFor(a.Occurrence, b.Occurrence) || IsRideFor(b.Occurrence, a.Occurrence)) continue;
                    string kind;
                    if (a.Occurrence.Start < b.Occurrence.End && b.Occurrence.Start < a.Occurrence.End)
                        kind = member.Role == Role.Caregiver ? "caregiver_overlap" : "overlap";
                    else if (b.FromPlaceId == a.Occurrence.Event.PlaceId && b.Occurrence.Start - a.Occurrence.End < TimeSpan.FromMinutes(b.TravelIn))
                        kind = "travel_infeasible";
                    else continue;
                    var key = (kind, a.Occurrence.OccurrenceId, b.Occurrence.OccurrenceId);
                    if (!found.TryGetValue(key, out var p))
                    {
                        var start = kind == "travel_infeasible" ? a.Occurrence.End : (a.Occurrence.Start > b.Occurrence.Start ? a.Occurrence.Start : b.Occurrence.Start);
                        var end = kind == "travel_infeasible" ? b.Occurrence.Start : (a.Occurrence.End < b.Occurrence.End ? a.Occurrence.End : b.Occurrence.End);
                        p = new Problem
                        {
                            Kind = kind, Start = start, End = end,
                            OccurrenceIds = [a.Occurrence.OccurrenceId, b.Occurrence.OccurrenceId],
                        };
                        found[key] = p;
                    }
                    p.Members.Add(member.Id);
                    var names = Names(p.Members);
                    p.Message = kind == "travel_infeasible"
                        ? $"{names}: not enough time to get from '{a.Occurrence.Event.Title}' to '{b.Occurrence.Event.Title}' ({b.TravelIn} min needed, {(int)(b.Occurrence.Start - a.Occurrence.End).TotalMinutes} min between)"
                        : $"{names}: '{a.Occurrence.Event.Title}' overlaps '{b.Occurrence.Event.Title}'";
                }
        }
        return found.Values.ToList();
    }

    /// <summary>All problems in range: overlaps, travel, care gaps and ride gaps.</summary>
    public List<Problem> Problems(IReadOnlyCollection<string>? kinds = null, IReadOnlyCollection<string>? members = null)
    {
        bool Want(string k) => kinds is null || kinds.Count == 0 || kinds.Contains(k);
        var list = new List<Problem>();
        if (Want("overlap") || Want("travel_infeasible") || Want("caregiver_overlap")) list.AddRange(Overlaps().Where(p => Want(p.Kind)));
        if (Want("care_gap")) list.AddRange(CareGaps());
        if (Want("ride_gap")) list.AddRange(RideGaps());
        MarkAccepted(list);
        if (members is { Count: > 0 }) list = list.Where(p => p.Members.Any(members.Contains)).ToList();
        return list.Where(p => p.End > From && p.Start < To).OrderBy(p => p.Start).ThenBy(p => p.Kind).ToList();
    }

    /// <summary>The event (series) IDs a problem is about: what an acceptance is matched on.</summary>
    public List<string> SeriesIds(Problem p) => p.OccurrenceIds
        .Select(id => _occurrences.FirstOrDefault(o => o.OccurrenceId == id)?.Event is { } e ? e.ParentId ?? e.Id : Occurrence.ParseId(id).EventId)
        .Distinct().Order().ToList();

    private void MarkAccepted(List<Problem> problems)
    {
        foreach (var p in problems.Where(p => p.Kind != "care_gap"))
        {
            var ids = p.EventIds = SeriesIds(p);
            var day = DateOnly.FromDateTime(p.Start);
            var a = _accepted.FirstOrDefault(a => a.Kind == p.Kind && a.Leg == p.Leg && a.EventIds.SequenceEqual(ids) && (a.Date is null || a.Date == day));
            if (a is null) continue;
            p.Resolved = true;
            p.ResolutionNote = a.Note;
            p.AcceptedProblemId = a.Id;
        }
    }

    // ------------------------------------------------------------------ important dates

    public List<ImportantDate> ImportantDates(DateTime today, IReadOnlyCollection<string>? members = null)
    {
        var list = new List<ImportantDate>();
        var always = _settings.ImportantCategories.Select(c => c.ToLowerInvariant()).ToHashSet();
        foreach (var o in _occurrences.Where(o => o.Start < To && o.End > From))
        {
            var e = o.Event;
            if (members is { Count: > 0 } && !e.Members.Any(members.Contains)) continue;
            var category = e.Category is not null && always.Contains(e.Category);
            if (!e.Important && !category) continue;
            list.Add(new ImportantDate(o.Start, e.Title, e.Important ? "flagged" : "category", e.Members, o.OccurrenceId, (o.Start.Date - today.Date).Days, null));
        }
        foreach (var m in _members.Values.Where(m => m.Birthday is not null))
        {
            if (members is { Count: > 0 } && !members.Contains(m.Id)) continue;
            var b = m.Birthday!.Value;
            for (var year = From.Year; year <= To.Year; year++)
            {
                var day = b.Month == 2 && b.Day == 29 && !DateTime.IsLeapYear(year) ? new DateTime(year, 2, 28) : new DateTime(year, b.Month, b.Day);
                if (day < From.Date || day >= To) continue;
                int? age = b.Year > 1900 ? year - b.Year : null;
                list.Add(new ImportantDate(day, $"{m.Name}'s birthday" + (age is null ? "" : $" ({age})"), "birthday", [m.Id], null, (day - today.Date).Days, age));
            }
        }
        return list.OrderBy(d => d.Date).ToList();
    }
}
