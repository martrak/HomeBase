using System.Text.Json.Nodes;

namespace Homebase.Core;

public static class ProposalTypes
{
    public const string CreateEvent = "create_event";
    public const string UpdateEvent = "update_event";
    public const string DeleteEvent = "delete_event";
    public const string AcceptGap = "accept_gap";
    public const string Place = "place";
    public const string Note = "note";
    public const string Member = "member";
    public const string UpdateMember = "update_member";
    public const string UpdateSettings = "update_settings";
    public const string Holiday = "holiday";
    public const string DeleteHoliday = "delete_holiday";
}

public static class ProposalStatus
{
    public const string Pending = "pending";
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";
    public const string AutoAccepted = "auto_accepted";
    /// <summary>Applied as soon as it was made, because the user had auto mode on; the card offers Revert.</summary>
    public const string Applied = "applied";
    /// <summary>Applied (or accepted), then undone by the user.</summary>
    public const string Reverted = "reverted";
    public const string Expired = "expired";
    public const string Withdrawn = "withdrawn";
    public const string Failed = "failed";
}

/// <summary>A write from Claude, waiting for the user to review it.</summary>
public sealed class Proposal
{
    public string Id { get; set; } = "";
    public string BatchId { get; set; } = "";
    public string Type { get; set; } = "";
    public string Status { get; set; } = ProposalStatus.Pending;
    public bool CarePlan { get; set; }
    /// <summary>
    /// A care plan the user spelled out themselves (who covers, and when): auto mode applies it like any other change.
    /// One Claude worked out still waits for review.
    /// </summary>
    public bool UserSpecified { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public string Summary { get; set; } = "";

    public CalendarEvent? Draft { get; set; }
    public string? TargetId { get; set; }
    /// <summary>occurrence, following or series</summary>
    public string Scope { get; set; } = "occurrence";
    public JsonObject? Changes { get; set; }
    public CalendarEvent? Before { get; set; }
    public DateTime? TargetStart { get; set; }
    /// <summary>The target is an all-day event or a whole-day holiday: the proposal lasts until that day ends, so
    /// "today is a day off" can still be accepted.</summary>
    public bool TargetAllDay { get; set; }
    public AcceptedGap? Gap { get; set; }
    public Place? Place { get; set; }
    public string? Note { get; set; }
    public Member? Member { get; set; }
    /// <summary>update_member / update_settings: the changed fields' current values, for the before/after diff.</summary>
    public JsonObject? BeforeValues { get; set; }
    /// <summary>holiday: the holiday to add, or (with an Id) the new version of an existing one.</summary>
    public Holiday? Holiday { get; set; }

    /// <summary>What check_draft found: problems this proposal would create.</summary>
    public List<Problem> Problems { get; set; } = [];
    /// <summary>Problems this proposal would fix.</summary>
    public List<Problem> Fixes { get; set; } = [];
    public List<string> UncertainMembers { get; set; } = [];
    public string? Confidence { get; set; }
    public string? SourceSnippet { get; set; }
    /// <summary>Short pointers on the card about what could still be added or refined (the assistant's questions live here, not in the chat).</summary>
    public List<string> Pointers { get; set; } = [];
    /// <summary>Follow-up suggestions the card shows once it's accepted; tapping one sends it to the assistant.</summary>
    public List<string> AfterAccept { get; set; } = [];
    public string? Reason { get; set; }
    public string? ResultId { get; set; }
    /// <summary>The change-log entries applying it wrote, so Revert can undo exactly those (newest first).</summary>
    public List<long> ChangeSeqs { get; set; } = [];
}

public sealed record DraftCheck(List<Problem> NewProblems, List<Problem> Fixed);

public sealed record Ghost(string ProposalId, string Change, Occurrence Occurrence);

public sealed record ReviewOutcome(List<Proposal> Accepted, List<Proposal> Rejected, List<Proposal> Failed)
{
    public string Notice()
    {
        var total = Accepted.Count + Rejected.Count + Failed.Count;
        var parts = new List<string> { $"{Accepted.Count} of {total} accepted" };
        if (Accepted.Count > 0)
            parts[0] += ": " + string.Join(", ", Accepted.Select(p => p.ResultId is { } id && p.Type is ProposalTypes.CreateEvent or ProposalTypes.UpdateEvent
                ? $"'{p.Summary}' (event_id {id})" : $"'{p.Summary}'"));
        if (Rejected.Count > 0) parts.Add("rejected: " + string.Join(", ", Rejected.Select(p => $"'{p.Summary}'")));
        if (Failed.Count > 0) parts.Add("failed: " + string.Join(", ", Failed.Select(p => $"'{p.Summary}' ({p.Reason})")));
        return "[Homebase] Proposal review: " + string.Join("; ", parts) + ".";
    }
}

/// <summary>
/// Holds Claude's pending writes. Each proposal is validated and checked (check_draft) when made;
/// trusted low-risk edits are applied at once; unreviewed proposals expire when their event starts or
/// after the configured number of days.
/// </summary>
public sealed class ProposalService(CalendarStore store)
{
    private readonly object _gate = new();

    public CalendarStore Store => store;

    /// <summary>
    /// Auto mode (the user's choice, per message): proposals are applied as they're made instead of waiting for review,
    /// and the card offers Revert. Care plans (fixes for care and ride gaps) still wait: they're choices about who looks
    /// after the children, so the user makes them.
    /// </summary>
    public bool AutoApply { get; set; }

    private static string NewId(string prefix) => prefix + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

    // ------------------------------------------------------------------ listing & expiry

    public IReadOnlyList<Proposal> List(string? status = null)
    {
        ExpireStale();
        var all = store.Proposals.ToList();
        lock (_gate) MarkCovered(all.Where(p => p.Status == ProposalStatus.Pending).ToList());
        return all.Where(p => status is null || p.Status == status).ToList();
    }

    /// <summary>
    /// Each pending proposal's problems are worked out as if it were the only one. Here, a problem another pending
    /// proposal takes care of (the event opens a care gap, the sitter booked alongside it closes it) is marked
    /// <see cref="Problem.CoveredBy"/> that proposal, so the card doesn't show it as a conflict. Recomputed on every
    /// listing: once the other proposal is rejected or expires, the conflict is back.
    /// </summary>
    private void MarkCovered(List<Proposal> pending)
    {
        foreach (var x in pending.SelectMany(p => p.Problems)) { x.CoveredById = null; x.CoveredBy = null; }
        if (pending.Count < 2) return;
        foreach (var p in pending)
        {
            var open = p.Problems.Where(x => !x.Resolved).ToList();
            if (open.Count == 0) continue;
            foreach (var q in pending)
            {
                if (q == p) continue;
                HashSet<string> remaining;
                try { remaining = Check([p, q]).NewProblems.Select(x => x.Key).ToHashSet(); }
                catch (StoreException) { continue; } // one of them no longer applies (its event is gone)
                foreach (var x in open.Where(x => x.CoveredById is null && !remaining.Contains(x.Key)))
                {
                    x.CoveredById = q.Id;
                    x.CoveredBy = q.Summary;
                }
                if (open.All(x => x.CoveredById is not null)) break;
            }
        }
    }

    public int ExpireStale()
    {
        lock (_gate)
        {
            var now = store.Clock.Now;
            var days = store.Settings.ProposalExpiryDays;
            var expired = new List<Proposal>();
            foreach (var p in store.Proposals.Where(p => p.Status == ProposalStatus.Pending))
            {
                string? reason = null;
                if (p.TargetStart is DateTime start && (p.TargetAllDay ? start.Date.AddDays(1) : start) <= now)
                    reason = p.TargetAllDay ? "its day has passed" : "its event has started";
                else if (days > 0 && p.CreatedAt.AddDays(days) <= now) reason = $"not reviewed within {days} days";
                if (reason is null) continue;
                p.Status = ProposalStatus.Expired;
                p.Reason = reason;
                p.ReviewedAt = now;
                expired.Add(p);
            }
            if (expired.Count > 0) store.SaveProposals(expired);
            return expired.Count;
        }
    }

    // ------------------------------------------------------------------ making proposals

    /// <summary>Validates, checks and saves a batch. Trusted edits are applied immediately.</summary>
    public List<Proposal> Propose(IEnumerable<Proposal> proposals)
    {
        lock (_gate)
        {
            var batch = NewId("b_");
            var now = store.Clock.Now;
            var saved = new List<Proposal>();
            foreach (var p in proposals)
            {
                p.Id = NewId("p_");
                p.BatchId = batch;
                p.CreatedAt = now;
                p.Status = ProposalStatus.Pending;
                Prepare(p);
                var check = Check([p]);
                p.Problems = check.NewProblems;
                p.Fixes = check.Fixed;
                var auto = AutoApply && (!p.CarePlan || p.UserSpecified);
                if (auto || IsTrusted(p))
                {
                    try
                    {
                        Apply(p);
                        p.Status = auto ? ProposalStatus.Applied : ProposalStatus.AutoAccepted;
                        p.ReviewedAt = now;
                    }
                    catch (StoreException ex)
                    {
                        p.Status = ProposalStatus.Failed;
                        p.Reason = ex.Message;
                    }
                }
                saved.Add(p);
            }
            // So the tool result tells Claude which of these problems its other waiting proposals take care of.
            MarkCovered([.. store.Proposals.Where(p => p.Status == ProposalStatus.Pending), .. saved.Where(p => p.Status == ProposalStatus.Pending)]);
            store.SaveProposals(saved);
            return saved;
        }
    }

    /// <summary>Validates a proposal against the store and fills in its summary, snapshot and expiry time.</summary>
    private void Prepare(Proposal p)
    {
        switch (p.Type)
        {
            case ProposalTypes.CreateEvent:
                if (p.Draft is null) throw new StoreException("Missing event draft.");
                store.ValidateEvent(p.Draft);
                p.Summary = $"{p.Draft.Title}, {Describe(p.Draft.Start, p.Draft.AllDay)}";
                p.TargetStart = p.Draft.Recurrence is null ? p.Draft.Start : null;
                p.TargetAllDay = p.Draft.AllDay;
                break;
            case ProposalTypes.UpdateEvent:
            case ProposalTypes.DeleteEvent:
                {
                    if (p.TargetId is null) throw new StoreException("Missing event_id.");
                    var occ = store.GetOccurrence(p.TargetId) ?? throw new StoreException($"Unknown event or occurrence '{p.TargetId}'.");
                    if (p.Scope is not ("occurrence" or "following" or "series")) throw new StoreException("scope must be occurrence, following or series.");
                    p.Before = occ.Event;
                    p.TargetStart = p.Scope == "series" && occ.IsRecurring ? null : occ.Start;
                    p.TargetAllDay = occ.Event.AllDay;
                    if (p.Type == ProposalTypes.UpdateEvent)
                    {
                        if (p.Changes is null || p.Changes.Count == 0) throw new StoreException("No changes given.");
                        var simulated = Simulate(store.Events.ToList(), p);
                        var after = simulated.FirstOrDefault(e => e.Id == "draft_" + p.Id) ?? simulated.FirstOrDefault(e => e.Id == occ.EventId);
                        if (after is not null) store.ValidateEvent(after);
                        p.Summary = $"Change {occ.Event.Title}, {Describe(occ.Start, occ.Event.AllDay)}" + (occ.IsRecurring ? $" ({p.Scope})" : "");
                    }
                    else p.Summary = $"Delete {occ.Event.Title}, {Describe(occ.Start, occ.Event.AllDay)}" + (occ.IsRecurring ? $" ({p.Scope})" : "");
                    break;
                }
            case ProposalTypes.AcceptGap:
                if (p.Gap is null) throw new StoreException("Missing gap.");
                store.ValidateGap(p.Gap);
                p.Summary = $"Accept care gap {TimeText.DayRange(p.Gap.Start, p.Gap.End)}: {p.Gap.Note}";
                p.TargetStart = p.Gap.Start;
                break;
            case ProposalTypes.Place:
                if (p.Place is null) throw new StoreException("Missing place.");
                store.ValidatePlace(p.Place);
                if (store.Places.Any(x => string.Equals(x.Name, p.Place.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new StoreException($"A place called '{p.Place.Name}' already exists.");
                p.Place.Id = "";
                p.Summary = $"New place: {p.Place.Name}";
                break;
            case ProposalTypes.Note:
                if (string.IsNullOrWhiteSpace(p.Note)) throw new StoreException("Empty note.");
                p.Summary = $"Note: {p.Note.Trim()}";
                break;
            case ProposalTypes.Member:
                if (p.Member is null) throw new StoreException("Missing member.");
                store.ValidateMember(p.Member);
                if (store.Members.Any(x => string.Equals(x.Name, p.Member.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new StoreException($"There is already a member called '{p.Member.Name}'.");
                p.Member.Id = "";
                p.Summary = $"New {p.Member.Role.ToString().ToLowerInvariant()}: {p.Member.Name}";
                break;
            case ProposalTypes.UpdateMember:
                {
                    if (p.TargetId is null) throw new StoreException("Missing member.");
                    var current = store.GetMember(p.TargetId) ?? throw new StoreException($"Unknown member '{p.TargetId}'.");
                    if (p.Changes is null || p.Changes.Count == 0) throw new StoreException("No changes given.");
                    foreach (var key in p.Changes.Select(c => c.Key))
                        if (!MemberFields.Contains(key)) throw new StoreException($"Can't change '{key}' on a member.");
                    store.ValidateMember(Patch(current, p.Changes));
                    p.BeforeValues = Pick(current, p.Changes);
                    p.Summary = $"Change {current.Name}: {string.Join(", ", p.Changes.Select(c => Label(c.Key)))}";
                    break;
                }
            case ProposalTypes.UpdateSettings:
                {
                    if (p.Changes is null || p.Changes.Count == 0) throw new StoreException("No changes given.");
                    foreach (var key in p.Changes.Select(c => c.Key))
                        if (!SettingsFields.Contains(key)) throw new StoreException($"'{key}' isn't a setting the assistant can change.");
                    var after = Patch(store.Settings, p.Changes);
                    if (after.WfhDriveMinutes < 0 || after.TravelBufferMinutes < 0 || after.ImportantLeadDays < 1) throw new StoreException("Minutes can't be negative and lead days must be at least 1.");
                    if (after.WakingEnd == after.WakingStart) throw new StoreException("Waking hours must not start and end at the same time.");
                    p.BeforeValues = Pick(store.Settings, p.Changes);
                    p.Summary = $"Change settings: {string.Join(", ", p.Changes.Select(c => Label(c.Key)))}";
                    break;
                }
            case ProposalTypes.Holiday:
                {
                    if (p.Holiday is null) throw new StoreException("Missing holiday.");
                    store.ValidateHoliday(p.Holiday);
                    var existing = string.IsNullOrEmpty(p.Holiday.Id) ? null : store.GetHoliday(p.Holiday.Id) ?? throw new StoreException($"Unknown holiday '{p.Holiday.Id}'.");
                    var when = p.Holiday.WhenText();
                    var members = store.Members.ToDictionary(m => m.Id, m => m.Name);
                    var off = p.Holiday.Off.Count == 0 ? "nobody off" : "off: " + string.Join(", ", p.Holiday.Off.Select(id => members.GetValueOrDefault(id, id)));
                    p.Summary = p.Holiday.IsPartial
                        ? $"{(existing is null ? "Off" : "Change time off")}: {OffNames(p.Holiday, members)}, {when}"
                        : $"{(existing is null ? "Holiday" : "Change holiday")}: {p.Holiday.Name}, {when} ({off})";
                    // Time off for part of a day lasts until that time; a whole-day holiday until the day ends.
                    p.TargetStart = p.Holiday.Start.ToDateTime(p.Holiday.IsPartial ? p.Holiday.StartTime!.Value : TimeOnly.MinValue);
                    p.TargetAllDay = !p.Holiday.IsPartial;
                    break;
                }
            case ProposalTypes.DeleteHoliday:
                {
                    var h = (p.TargetId is null ? null : store.GetHoliday(p.TargetId)) ?? throw new StoreException($"Unknown holiday '{p.TargetId}'.");
                    p.Summary = h.IsPartial
                        ? $"Remove time off: {OffNames(h, store.Members.ToDictionary(m => m.Id, m => m.Name))}, {h.WhenText()}"
                        : $"Remove holiday: {h.Name}, {h.Start:ddd d MMM}";
                    break;
                }
            default:
                throw new StoreException($"Unknown proposal type '{p.Type}'.");
        }
    }

    /// <summary>Member fields (camelCase) the assistant may propose changing.</summary>
    public static readonly HashSet<string> MemberFields = ["name", "role", "aliases", "birthday", "canDrive", "canStayAlone", "workHours"];

    /// <summary>Household settings the assistant may propose changing. Not trusted actions, sign-in or assistant settings.</summary>
    public static readonly HashSet<string> SettingsFields = ["wfhDriveMinutes", "travelBufferMinutes", "wakingStart", "wakingEnd", "allDayIsBusy", "importantCategories", "importantLeadDays"];

    /// <summary>A copy of <paramref name="value"/> with camelCase <paramref name="changes"/> written over it.</summary>
    public static T Patch<T>(T value, JsonObject changes)
    {
        var node = System.Text.Json.JsonSerializer.SerializeToNode(value, Json.Web)!.AsObject();
        foreach (var (k, v) in changes) node[k] = v?.DeepClone();
        try { return System.Text.Json.JsonSerializer.Deserialize<T>(node, Json.Web)!; }
        catch (System.Text.Json.JsonException ex) { throw new StoreException($"Can't apply the change: {ex.Message}"); }
    }

    private static string OffNames(Holiday h, Dictionary<string, string> members) =>
        h.Off.Count == 0 ? "nobody" : string.Join(", ", h.Off.Select(id => members.GetValueOrDefault(id, id)));

    private static JsonObject Pick<T>(T value, JsonObject changes)
    {
        var node = System.Text.Json.JsonSerializer.SerializeToNode(value, Json.Web)!.AsObject();
        var picked = new JsonObject();
        foreach (var (k, _) in changes) picked[k] = node[k]?.DeepClone();
        return picked;
    }

    private static string Label(string camel) => System.Text.RegularExpressions.Regex.Replace(camel, "([A-Z])", " $1").ToLowerInvariant();

    private static string Describe(DateTime start, bool allDay) => allDay ? TimeText.Day(start) : $"{TimeText.Day(start)} {TimeText.Clock(start)}";

    private bool IsTrusted(Proposal p)
    {
        if (p.Type != ProposalTypes.UpdateEvent || p.Changes is null || p.Changes.Count == 0) return false;
        var trusted = store.Settings.TrustedActions;
        foreach (var key in p.Changes.Select(c => Json.ToCamel(c.Key)))
        {
            if (key == "notes" && trusted.Contains("event_notes")) continue;
            if (key == "important" && trusted.Contains("event_important")) continue;
            return false;
        }
        return true;
    }

    // ------------------------------------------------------------------ review

    public ReviewOutcome Review(IEnumerable<string> accept, IEnumerable<string> reject, IReadOnlyDictionary<string, CalendarEvent>? edits = null)
    {
        lock (_gate)
        {
            ExpireStale();
            var now = store.Clock.Now;
            var accepted = new List<Proposal>();
            var rejected = new List<Proposal>();
            var failed = new List<Proposal>();
            foreach (var id in accept)
            {
                var p = store.GetProposal(id) ?? throw new StoreException($"Unknown proposal '{id}'.");
                if (p.Status != ProposalStatus.Pending) throw new StoreException($"'{p.Summary}' is already {p.Status}.");
                if (edits is not null && edits.TryGetValue(id, out var edited))
                {
                    if (p.Type != ProposalTypes.CreateEvent) throw new StoreException("Only new events can be edited before accepting.");
                    p.Draft = edited;
                }
                try
                {
                    Apply(p);
                    p.Status = ProposalStatus.Accepted;
                    accepted.Add(p);
                }
                catch (StoreException ex)
                {
                    p.Status = ProposalStatus.Failed;
                    p.Reason = ex.Message;
                    failed.Add(p);
                }
                p.ReviewedAt = now;
            }
            foreach (var id in reject)
            {
                var p = store.GetProposal(id) ?? throw new StoreException($"Unknown proposal '{id}'.");
                if (p.Status != ProposalStatus.Pending) continue;
                p.Status = ProposalStatus.Rejected;
                p.ReviewedAt = now;
                rejected.Add(p);
            }
            store.SaveProposals(accepted.Concat(rejected).Concat(failed));
            return new ReviewOutcome(accepted, rejected, failed);
        }
    }

    /// <summary>
    /// Undoes an applied (or accepted) proposal: the change-log entries it wrote, newest first. Entries already undone
    /// in History are skipped. Like Undo in History, it restores what was there before, over later edits to the same thing.
    /// </summary>
    public Proposal Revert(string id, Actor actor)
    {
        lock (_gate)
        {
            var p = store.GetProposal(id) ?? throw new StoreException($"Unknown proposal '{id}'.");
            if (p.Status is not (ProposalStatus.Applied or ProposalStatus.AutoAccepted or ProposalStatus.Accepted))
                throw new StoreException($"'{p.Summary}' is {p.Status}: there's nothing to revert.");
            if (p.ChangeSeqs.Count == 0) throw new StoreException("This change was made before it could be reverted from its card. Undo it in History.");
            store.UndoAll(p.ChangeSeqs, actor);
            p.Status = ProposalStatus.Reverted;
            p.ReviewedAt = store.Clock.Now;
            store.SaveProposals([p]);
            return p;
        }
    }

    public Proposal Withdraw(string id)
    {
        lock (_gate)
        {
            var p = store.GetProposal(id) ?? throw new StoreException($"Unknown proposal '{id}'.");
            if (p.Status != ProposalStatus.Pending) throw new StoreException($"It is already {p.Status}.");
            p.Status = ProposalStatus.Withdrawn;
            p.ReviewedAt = store.Clock.Now;
            store.SaveProposals([p]);
            return p;
        }
    }

    private void Apply(Proposal p) => p.ChangeSeqs = store.Record(() => ApplyCore(p));

    private void ApplyCore(Proposal p)
    {
        switch (p.Type)
        {
            case ProposalTypes.CreateEvent:
                var draft = Json.Clone(p.Draft!);
                draft.Id = "";
                p.ResultId = store.CreateEvent(draft, Actor.Assistant).Id;
                break;
            case ProposalTypes.UpdateEvent:
                p.ResultId = store.UpdateEvent(p.TargetId!, p.Scope, p.Changes!, Actor.Assistant).Id;
                break;
            case ProposalTypes.DeleteEvent:
                store.DeleteEvent(p.TargetId!, p.Scope, Actor.Assistant);
                break;
            case ProposalTypes.AcceptGap:
                p.ResultId = store.AcceptGap(p.Gap!, Actor.Assistant).Id;
                break;
            case ProposalTypes.Place:
                p.ResultId = store.SavePlace(Json.Clone(p.Place!), Actor.Assistant).Id;
                break;
            case ProposalTypes.Note:
                store.AppendNote(p.Note!, Actor.Assistant);
                break;
            case ProposalTypes.Member:
                p.ResultId = store.SaveMember(Json.Clone(p.Member!), Actor.Assistant).Id;
                break;
            case ProposalTypes.UpdateMember:
                {
                    // Patch the member as they are now, so edits made since the proposal aren't undone.
                    var current = store.GetMember(p.TargetId!) ?? throw new StoreException("That member no longer exists.");
                    p.ResultId = store.SaveMember(Patch(current, p.Changes!), Actor.Assistant).Id;
                    break;
                }
            case ProposalTypes.UpdateSettings:
                store.SaveSettings(Patch(store.Settings, p.Changes!), Actor.Assistant);
                break;
            case ProposalTypes.Holiday:
                p.ResultId = store.SaveHoliday(Json.Clone(p.Holiday!), Actor.Assistant).Id;
                break;
            case ProposalTypes.DeleteHoliday:
                store.DeleteHoliday(p.TargetId!, Actor.Assistant);
                break;
        }
    }

    // ------------------------------------------------------------------ hypothetical checks

    /// <summary>The event list as it would be if the proposal were accepted.</summary>
    public static List<CalendarEvent> Simulate(List<CalendarEvent> events, Proposal p)
    {
        var list = events.Select(Json.Clone).ToList();
        switch (p.Type)
        {
            case ProposalTypes.CreateEvent when p.Draft is not null:
                var d = Json.Clone(p.Draft);
                d.Id = string.IsNullOrEmpty(p.Id) ? "draft" : "draft_" + p.Id;
                list.Add(d);
                break;
            case ProposalTypes.UpdateEvent or ProposalTypes.DeleteEvent when p.TargetId is not null:
                {
                    var (eventId, occStart) = Occurrence.ParseId(p.TargetId);
                    var target = list.FirstOrDefault(e => e.Id == eventId);
                    if (target is null) break;
                    var whole = target.Recurrence is null || occStart is null || p.Scope == "series";
                    if (p.Type == ProposalTypes.DeleteEvent)
                    {
                        if (whole) list.RemoveAll(e => e.Id == eventId || e.ParentId == eventId);
                        else if (p.Scope == "following") target.Recurrence = RecurrenceRule.WithUntil(target.Recurrence!, occStart!.Value);
                        else target.ExDates.Add(occStart!.Value);
                        break;
                    }
                    var changes = p.Changes ?? [];
                    if (whole)
                    {
                        list[list.IndexOf(target)] = CalendarStore.ApplyPatch(target, changes);
                        break;
                    }
                    var single = Json.Clone(target);
                    single.Id = "draft_" + p.Id;
                    single.ParentId = target.Id;
                    single.OriginalStart = occStart;
                    single.Start = occStart!.Value;
                    single.End = occStart.Value + target.Duration;
                    if (p.Scope == "following")
                    {
                        single.Recurrence = RecurrenceRule.WithoutCount(target.Recurrence!);
                        target.Recurrence = RecurrenceRule.WithUntil(target.Recurrence!, occStart.Value);
                        single.ParentId = null;
                        single.OriginalStart = null;
                    }
                    else
                    {
                        single.Recurrence = null;
                        single.ExDates = [];
                        target.ExDates.Add(occStart.Value);
                    }
                    list.Add(CalendarStore.ApplyPatch(single, changes));
                    break;
                }
        }
        return list;
    }

    private (DateTime From, DateTime To) WindowFor(IEnumerable<Proposal> proposals)
    {
        var times = new List<DateTime>();
        foreach (var p in proposals)
        {
            switch (p.Type)
            {
                case ProposalTypes.CreateEvent when p.Draft is not null:
                    times.Add(p.Draft.Start);
                    times.Add(p.Draft.Recurrence is null ? p.Draft.End : p.Draft.Start.AddDays(28));
                    break;
                case ProposalTypes.UpdateEvent or ProposalTypes.DeleteEvent when p.TargetId is not null:
                    if (store.GetOccurrence(p.TargetId) is { } occ)
                    {
                        times.Add(occ.Start);
                        times.Add(occ.IsRecurring && p.Scope != "occurrence" ? occ.Start.AddDays(28) : occ.End);
                    }
                    if (p.Changes?["start"] is JsonNode s && DateTime.TryParse(s.ToString(), out var ns)) times.Add(ns);
                    if (p.Changes?["end"] is JsonNode en && DateTime.TryParse(en.ToString(), out var ne)) times.Add(ne);
                    break;
                case ProposalTypes.AcceptGap when p.Gap is not null:
                    times.Add(p.Gap.Start);
                    times.Add(p.Gap.End);
                    break;
                case ProposalTypes.Holiday when p.Holiday is not null:
                    times.Add(p.Holiday.Start.ToDateTime(TimeOnly.MinValue));
                    times.Add(p.Holiday.End.ToDateTime(TimeOnly.MinValue).AddDays(1));
                    if (p.Holiday.Id != "" && store.GetHoliday(p.Holiday.Id) is { } old)
                    {
                        times.Add(old.Start.ToDateTime(TimeOnly.MinValue));
                        times.Add(old.End.ToDateTime(TimeOnly.MinValue).AddDays(1));
                    }
                    break;
                case ProposalTypes.DeleteHoliday when p.TargetId is not null && store.GetHoliday(p.TargetId) is { } gone:
                    times.Add(gone.Start.ToDateTime(TimeOnly.MinValue));
                    times.Add(gone.End.ToDateTime(TimeOnly.MinValue).AddDays(1));
                    break;
            }
        }
        // Member and settings changes affect every day; look at the next two weeks.
        if (proposals.Any(p => p.Type is ProposalTypes.UpdateMember or ProposalTypes.UpdateSettings))
        {
            times.Add(store.Clock.Now.Date);
            times.Add(store.Clock.Now.Date.AddDays(14));
        }
        if (times.Count == 0) return (store.Clock.Now.Date, store.Clock.Now.Date.AddDays(1));
        return (times.Min().Date.AddDays(-1), times.Max().Date.AddDays(2));
    }

    /// <summary>Conflicts and gaps that would appear (and disappear) if all the proposals were accepted.</summary>
    public DraftCheck Check(IReadOnlyCollection<Proposal> proposals)
    {
        var (from, to) = WindowFor(proposals);
        var events = store.Events.ToList();
        var gaps = store.AcceptedGaps.ToList();
        var after = events;
        foreach (var p in proposals)
        {
            after = Simulate(after, p);
            if (p.Type == ProposalTypes.AcceptGap && p.Gap is not null) gaps = [.. gaps, p.Gap];
        }
        var members = store.Members;
        var places = store.Places;
        var settings = store.Settings;
        var afterMembers = members.ToList();
        var afterSettings = settings;
        foreach (var p in proposals)
        {
            if (p.Type == ProposalTypes.UpdateMember && p.Changes is not null && afterMembers.FindIndex(m => m.Id == p.TargetId) is var i and >= 0)
                afterMembers[i] = Patch(afterMembers[i], p.Changes);
            if (p.Type == ProposalTypes.UpdateSettings && p.Changes is not null) afterSettings = Patch(afterSettings, p.Changes);
        }
        var holidays = store.Holidays.ToList();
        var afterHolidays = holidays.ToList();
        foreach (var p in proposals)
        {
            if (p.Type == ProposalTypes.Holiday && p.Holiday is not null)
            {
                afterHolidays.RemoveAll(h => h.Id == p.Holiday.Id && p.Holiday.Id != "");
                afterHolidays.Add(p.Holiday);
            }
            if (p.Type == ProposalTypes.DeleteHoliday) afterHolidays.RemoveAll(h => h.Id == p.TargetId);
        }
        var accepted = store.AcceptedProblems;
        var beforeProblems = new Planner(members, places, settings, events, store.AcceptedGaps, from, to, holidays, accepted).Problems().Where(p => !p.Resolved).ToList();
        var afterProblems = new Planner(afterMembers, places, afterSettings, after, gaps, from, to, afterHolidays, accepted).Problems().Where(p => !p.Resolved).ToList();
        var beforeKeys = beforeProblems.Select(p => p.Key).ToHashSet();
        var afterKeys = afterProblems.Select(p => p.Key).ToHashSet();
        return new DraftCheck(
            afterProblems.Where(p => !beforeKeys.Contains(p.Key)).ToList(),
            beforeProblems.Where(p => !afterKeys.Contains(p.Key)).ToList());
    }

    /// <summary>Pending changes as they'd look in the calendar: dashed additions and struck-through removals.</summary>
    public List<Ghost> Ghosts(DateTime from, DateTime to)
    {
        var events = store.Events.ToList();
        var before = CalendarStore.Expand(events, from, to);
        string Sig(Occurrence o) => $"{o.Event.Title}|{o.Start:O}|{o.End:O}|{string.Join(",", o.Event.Members)}|{o.Event.Notes}|{o.Event.Important}|{o.Event.PlaceId}";
        var beforeSigs = before.ToDictionary(o => o.OccurrenceId, Sig);
        var ghosts = new List<Ghost>();
        foreach (var p in List(ProposalStatus.Pending).Where(p => p.Type is ProposalTypes.CreateEvent or ProposalTypes.UpdateEvent or ProposalTypes.DeleteEvent))
        {
            var after = CalendarStore.Expand(Simulate(events, p), from, to);
            var afterById = after.ToDictionary(o => o.OccurrenceId);
            foreach (var o in after)
                if (!beforeSigs.TryGetValue(o.OccurrenceId, out var sig) || sig != Sig(o))
                    ghosts.Add(new Ghost(p.Id, "add", o));
            foreach (var o in before)
                if (!afterById.TryGetValue(o.OccurrenceId, out var a) || Sig(a) != beforeSigs[o.OccurrenceId])
                    ghosts.Add(new Ghost(p.Id, "remove", o));
        }
        return ghosts;
    }
}
