using System.Text.Json;
using System.Text.Json.Nodes;

namespace Homebase.Core;

public sealed record ToolDef(string Name, string Description, JsonObject InputSchema, Func<JsonObject, string> Handler);

/// <summary>
/// The calendar tools Claude uses (design doc 03). Reads are immediate; writes become proposals; UI tools
/// steer the open calendars. Every tool returns JSON. Claude writes the prose.
/// </summary>
public sealed class AssistantTools(CalendarStore store, ProposalService proposals)
{
    /// <summary>UI commands for open browsers: show_date, highlight, set_filter.</summary>
    public event Action<string, JsonObject>? UiCommand;

    private DraftReader Reader => new(store);

    // ------------------------------------------------------------------ schema helpers

    private static JsonObject Obj(JsonObject props, params string[] required)
    {
        var o = new JsonObject { ["type"] = "object", ["properties"] = props };
        if (required.Length > 0) o["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray());
        return o;
    }

    private static JsonObject Str(string d) => new() { ["type"] = "string", ["description"] = d };
    private static JsonObject Int(string d) => new() { ["type"] = "integer", ["description"] = d };
    private static JsonObject Bool(string d) => new() { ["type"] = "boolean", ["description"] = d };
    private static JsonObject Arr(JsonObject items, string d) => new() { ["type"] = "array", ["items"] = items, ["description"] = d };
    private static JsonObject StrArr(string d) => Arr(new JsonObject { ["type"] = "string" }, d);
    private static JsonObject Any(string d) => new() { ["type"] = "object", ["description"] = d, ["additionalProperties"] = true };

    private static JsonObject Range() => new()
    {
        ["from"] = Str("Start, ISO 8601 date or date-time. Default: today."),
        ["to"] = Str("End, ISO 8601. A date alone means through the end of that day. Default: a week after 'from'."),
    };

    private static JsonObject With(JsonObject a, JsonObject b)
    {
        foreach (var (k, v) in b) a[k] = v?.DeepClone();
        return a;
    }

    private static JsonObject EventDraftSchema() => Obj(new JsonObject
    {
        ["title"] = Str("Event title"),
        ["members"] = StrArr("Member IDs (names and aliases also work). At least one."),
        ["start"] = Str("ISO 8601 start, e.g. 2026-11-20T16:00 (household time) or with an offset"),
        ["end"] = Str("ISO 8601 end. Or give duration_minutes. Default 1 hour, or 1 day for all-day."),
        ["duration_minutes"] = Int("Alternative to end"),
        ["all_day"] = Bool("All-day event"),
        ["busy"] = Bool("Required with all_day. true: the members are out or unavailable all day (a trip, a show in another city, 'Grandma away'), so they can't watch kids or drive. false: only a marker (spirit day, bin day), they're around as usual. Never inferred from the location: if the user hasn't said, propose with false and ask in follow_up. Not for days off from work or school: those are propose_holiday."),
        ["recurrence"] = Str("RRULE, e.g. FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR;UNTIL=20270625"),
        ["location"] = Str("A saved place ID/name, or a free-text address"),
        ["kind"] = Str("normal (default) or care (an adult or caregiver looking after the listed children)"),
        ["supervised"] = Bool("The event looks after the children in it (school, camp, coached practice)"),
        ["kids_along"] = Bool("Children listed are with the adults listed"),
        ["transport"] = Str("Child events with a location: needs_ride (default), self, arranged"),
        ["transport_note"] = Str("Who is driving when arranged, e.g. carpool with the Smiths"),
        ["driver_out"] = Str("Member who drives there"),
        ["driver_back"] = Str("Member who drives back"),
        ["travel_in"] = Int("Override travel minutes there"),
        ["travel_out"] = Int("Override travel minutes back"),
        ["notes"] = Str("Free text"),
        ["follow_up"] = Str("The question you're still asking about this event, in a few words (e.g. 'What time does it end?', 'Who drives?'). Set it whenever you propose with a detail missing or guessed and ask about it in the card's pointers; the calendar marks the event until it's answered. Clear it (null) with propose_update once nothing is left to ask."),
        ["checklist"] = Arr(Obj(new JsonObject
        {
            ["text"] = Str("What to bring or do, short (e.g. 'Goggles', 'Fill water bottle')"),
            ["leg"] = Str("out (default): before leaving home. back: before leaving the place to come home (e.g. 'Wet kit bag', 'Collect coats')"),
            ["id"] = Str("Existing item's ID, to keep it (and its ticks) when changing the list"),
        }, "text"), "Checklist for the event. In propose_update it replaces the whole list: include the items that stay, with their ids. [] clears it."),
        ["category"] = Str("school, work, medical, sport, social, travel, other"),
        ["in_feed"] = Bool("Whether it goes on the calendar subscription feed (the family's phone calendars). Leave it out: everything goes on except repeating supervised events. Set false only when the user says to keep an event off it, true to put a repeating supervised event on it."),
        ["important"] = Bool("Mark as an important date"),
        ["remind_minutes"] = Arr(new JsonObject { ["type"] = "integer" }, "Reminders: minutes before the start when a notification goes to the phones of the people in the event (every adult for a kids-only event). At most 5, up to two weeks (20160) before. E.g. 60 = an hour before, 1440 = a day before; 'the evening before at 7pm' for a 4pm event = 21 hours = 1260. All-day events start at midnight: 300 = the evening before at 7pm, -480 = 8am on the day. In propose_update it replaces the list; [] clears it."),
        ["source"] = Str("import_image, import_text, import_ics, or omit for chat"),
        ["source_ref"] = Str("Import file path or other reference"),
        ["source_snippet"] = Str("The text this was extracted from, shown to the user in review"),
        ["confidence"] = Str("Short note on anything uncertain (e.g. 'year guessed', 'time missing')"),
        ["uncertain_members"] = StrArr("Members you guessed, so the review highlights them"),
        ["pointers"] = StrArr("propose_events: this event's own card pointers (see the tool's pointers)"),
        ["after_accept"] = StrArr("propose_events: this event's own follow-up suggestions (see the tool's after_accept)"),
    }, "title", "members", "start");

    private const string PointersHelp =
        "Prompts on the proposal card the user can tap to clarify or refine it, written as the user talking to you, a few words " +
        "each, most useful first, at most 4. End one with '…' when the user has to finish it ('It ends at…', 'The address is…'): " +
        "tapping puts it in their message box. A whole one ('Steve is driving', 'Add a packing list', 'Make it weekly') is sent as " +
        "it is. The user sees no chat text when you propose, so these are how you ask about what's missing or guessed.";
    private const string AfterAcceptHelp =
        "Once accepted, the card collapses to an 'Added' line with these prompts for adding more detail to it, phrased as the user " +
        "talking to you, a few words each, most useful first, at most 3. Aim at what's still missing and would help on the day, a checklist " +
        "first when it has none ('Add a packing list', 'Add to the list: …'), then the place ('It's at…'), who drives ('Steve is driving'), a reminder ('Remind me the evening " +
        "before'), notes ('Add the room number…'). End with '…' when the user must finish it. Tapping one sends it to you (or puts it " +
        "in the message box to finish). Only suggest what Homebase can do. Omit when the event is complete.";

    /// <summary>The card notes of the propose_* call under way, for proposals that don't carry their own.</summary>
    private (List<string> Pointers, List<string> AfterAccept) _card = ([], []);

    /// <summary>Every propose_* tool takes pointers and after_accept for the cards it makes.</summary>
    private ToolDef WithCardNotes(ToolDef t)
    {
        if (!t.Name.StartsWith("propose_", StringComparison.Ordinal)) return t;
        var schema = (JsonObject)t.InputSchema.DeepClone();
        var props = (JsonObject)schema["properties"]!;
        props["pointers"] = StrArr(PointersHelp);
        props["after_accept"] = StrArr(AfterAcceptHelp);
        return t with
        {
            InputSchema = schema,
            Handler = a =>
            {
                _card = (Strings(a, "pointers"), Strings(a, "after_accept", 3));
                try { return t.Handler(a); }
                finally { _card = ([], []); }
            },
        };
    }

    private static List<string> Strings(JsonObject a, string key, int max = 4) =>
        a[key] is JsonArray arr
            ? arr.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s.Trim() : null)
                .Where(s => !string.IsNullOrEmpty(s)).Select(s => s!.Length > 120 ? s[..120] : s!).Take(max).ToList()
            : [];

    /// <summary>Saves proposals with the call's card notes on those that have none of their own.</summary>
    private List<Proposal> Propose(List<Proposal> list)
    {
        foreach (var p in list)
        {
            if (p.Pointers.Count == 0) p.Pointers = [.. _card.Pointers];
            if (p.AfterAccept.Count == 0) p.AfterAccept = [.. _card.AfterAccept];
        }
        return proposals.Propose(list);
    }

    public IReadOnlyList<ToolDef> All => _all ??= Build().Select(WithCardNotes).ToList();
    private IReadOnlyList<ToolDef>? _all;

    private List<ToolDef> Build() =>
    [
        // ---------------- read
        new("get_context", "Today's date and time, the household time zone, members (id, name, aliases, role, can_drive, can_stay_alone, work hours, birthday), saved places, settings that matter, upcoming holidays, the one-off (non-repeating) events of the next 90 days, a summary of the repeating ones (rule, time, next date), and the household notes. Call this first in a session; when the user mentions an event by name, match it against upcoming_events.",
            Obj(new JsonObject()), _ => GetContext()),
        new("list_events", "Events in a range, with recurrences expanded into occurrences. Each has an occurrence_id to use with other tools.",
            Obj(With(Range(), new JsonObject { ["members"] = StrArr("Only events for these members"), ["category"] = Str("Only this category") })), ListEvents),
        new("get_event", "Full details of an event or occurrence, including travel and the series rule.",
            Obj(new JsonObject { ["event_id"] = Str("Event or occurrence ID") }, "event_id"), GetEvent),
        new("search_events", "Find events by text in the title, notes or location. Default range: a year back to a year ahead.",
            Obj(With(Range(), new JsonObject { ["text"] = Str("Words to look for") }), "text"), SearchEvents),
        new("find_free_time", "Open slots shared by all the listed members. Busy time includes events with travel, driving trips and work hours. Searches at most a year.",
            Obj(With(Range(), new JsonObject
            {
                ["members"] = StrArr("Members who must all be free"),
                ["min_duration"] = Int("Minimum slot length in minutes (default 30)"),
                ["within_hours"] = Str("Only within these hours each day, e.g. 17:00-21:00 (default: waking hours)"),
            }), "members"), FindFreeTime),
        new("find_conflicts", "Overlaps, travel-infeasible pairs, care gaps and ride gaps in a range.",
            Obj(With(Range(), new JsonObject
            {
                ["members"] = StrArr("Only problems involving these members"),
                ["kinds"] = StrArr("overlap, travel_infeasible, care_gap, ride_gap, caregiver_overlap"),
            })), FindConflicts),
        new("find_care_gaps", "Times each child is uncovered (no free adult while at home, supervised event, care event, event shared with an adult or caregiver, or driver on the way; an unsupervised event away from home with no adult in it is a gap), with the events that cause it. Accepted gaps come back with resolved=true.",
            Obj(With(Range(), new JsonObject { ["children"] = StrArr("Only these children") })), FindCareGaps),
        new("get_coverage", "Who covers each child over the range, segment by segment. For 'who's watching the kids Saturday?'.",
            Obj(With(Range(), new JsonObject { ["children"] = StrArr("Only these children") })), GetCoverage),
        new("check_draft", "Conflicts and gaps that would appear (new_problems) or disappear (fixes) if these changes were accepted. Call before proposing.",
            Obj(new JsonObject
            {
                ["events"] = Arr(EventDraftSchema(), "New event drafts"),
                ["updates"] = Arr(Obj(new JsonObject { ["event_id"] = Str("Event or occurrence ID"), ["changes"] = Any("Fields to change"), ["scope"] = Str("occurrence (default), following, series") }), "Changes to existing events"),
                ["deletes"] = Arr(Obj(new JsonObject { ["event_id"] = Str("Event or occurrence ID"), ["scope"] = Str("occurrence (default), following, series") }), "Deletions"),
            }), CheckDraft),
        new("list_places", "Saved places with travel estimates from home and to other places.", Obj(new JsonObject()), _ => ListPlaces()),
        new("get_travel_time", "Travel estimate in minutes between two saved places (IDs or names; omit 'from' for home), and where it came from: manual, cached or unknown.",
            Obj(new JsonObject { ["from"] = Str("Place ID or name (default home)"), ["to"] = Str("Place ID or name") }, "to"), GetTravelTime),
        new("upcoming", "What's next from now, today first.",
            Obj(new JsonObject { ["days"] = Int("How many days ahead (default 7)"), ["members"] = StrArr("Only these members"), ["important_only"] = Bool("Only important dates") }), Upcoming),
        new("important_dates", "Birthdays, events flagged important, and events in always-important categories.",
            Obj(With(Range(), new JsonObject { ["members"] = StrArr("Only these members") })), ImportantDates),
        new("list_changes", "The change log: who changed what and when (user or assistant), with before/after. For 'what did I add last week?'. Newest first.",
            Obj(With(Range(), new JsonObject
            {
                ["actor"] = Str("user or assistant"),
                ["members"] = StrArr("Only changes mentioning these members"),
                ["event_id"] = Str("Only changes to this event"),
                ["limit"] = Int("Max entries (default 50)"),
            })), ListChanges),

        // ---------------- write (proposals)
        new("propose_events", "Propose new events. Nothing changes until the user accepts in the review list. Each draft must name at least one member. Returns proposal IDs and any conflicts or care gaps the drafts would cause; offer a care plan in the same turn for any new gap.",
            Obj(new JsonObject { ["events"] = Arr(EventDraftSchema(), "Event drafts") }, "events"), ProposeEvents),
        new("propose_update", "Propose changing an event. For a repeating event, scope says whether it is this occurrence only (default), this and following, or the whole series. Shown as a before/after diff.",
            Obj(new JsonObject
            {
                ["event_id"] = Str("Event or occurrence ID"),
                ["changes"] = Any("Fields to change, same names as in event drafts (title, members, start, end, location, notes, follow_up, checklist, important, kids_along, driver_out, ...)"),
                ["scope"] = Str("occurrence (default), following, series"),
            }, "event_id", "changes"), ProposeUpdate),
        new("propose_delete", "Propose deleting events. For a repeating event, an occurrence ID with scope occurrence cancels just that day (e.g. a no-school day).",
            Obj(new JsonObject { ["event_ids"] = StrArr("Event or occurrence IDs"), ["scope"] = Str("occurrence (default), following, series") }, "event_ids"), ProposeDelete),
        new("propose_care_plan", "Fix a care or ride gap. plan.type: care_event (a care event: caregiver/adult plus children), update_event (e.g. set kids_along, a driver, or move an event), or accept_gap (deliberately accept the gap with a note).",
            Obj(new JsonObject
            {
                ["gap"] = Obj(new JsonObject { ["children"] = StrArr("Children"), ["start"] = Str("Gap start"), ["end"] = Str("Gap end") }),
                ["plan"] = Obj(new JsonObject
                {
                    ["type"] = Str("care_event, update_event or accept_gap"),
                    ["event"] = Any("care_event: an event draft (kind care is set for you)"),
                    ["event_id"] = Str("update_event: event or occurrence ID"),
                    ["changes"] = Any("update_event: fields to change"),
                    ["scope"] = Str("update_event: occurrence (default), following, series"),
                    ["note"] = Str("accept_gap: why it is fine"),
                }, "type"),
                ["user_specified"] = Bool("True only when the user spelled this plan out themselves: who covers and when (\"Grandma has the kids Saturday 7-10\"). False when you chose the caregiver, the times or the approach. In auto mode a user-specified plan is applied at once; any other waits for review."),
            }, "plan"), ProposeCarePlan),
        new("propose_place", "Propose a new saved place.",
            Obj(new JsonObject { ["name"] = Str("Name, e.g. North Field"), ["address"] = Str("Address"), ["travel_from_home"] = Int("Minutes from home") }, "name"), ProposePlace),
        new("propose_note", "Propose adding a line to the household notes (facts that should outlast the session, e.g. 'soccer is always at the north field').",
            Obj(new JsonObject { ["text"] = Str("The note") }, "text"), ProposeNote),
        new("propose_member", "Propose adding a family member, caregiver or friend who isn't in the household yet. role is required; ask the user if it isn't clear. Events can only name existing members, so propose the member first and their events once the member is accepted.",
            Obj(new JsonObject
            {
                ["name"] = Str("Name"),
                ["role"] = Str("adult, child, caregiver or friend (someone outside the household: never covers or drives the kids)"),
                ["aliases"] = StrArr("Other names used for them"),
                ["birthday"] = Str("YYYY-MM-DD"),
                ["can_drive"] = Bool("Adults and caregivers: can do drop-off and pick-up"),
                ["can_stay_alone"] = Bool("Children: never needs cover"),
            }, "name", "role"), ProposeMember),
        new("propose_member_update", "Propose changing an existing member: role, can_drive (adults and caregivers; some caregivers drive, some don't), can_stay_alone (children), name, aliases, birthday, or work_hours. work_hours replaces the member's whole list, so include the blocks that stay. Comes back with the ride/care problems it would create or fix.",
            Obj(new JsonObject
            {
                ["member"] = Str("Member ID or name"),
                ["changes"] = Obj(new JsonObject
                {
                    ["name"] = Str("New name"),
                    ["role"] = Str("adult, child, caregiver or friend (someone outside the household: never covers or drives the kids)"),
                    ["aliases"] = StrArr("Other names (replaces the list)"),
                    ["birthday"] = Str("YYYY-MM-DD"),
                    ["can_drive"] = Bool("Can do drop-off and pick-up (not children)"),
                    ["can_stay_alone"] = Bool("Children: never needs cover"),
                    ["work_hours"] = Arr(Obj(new JsonObject
                    {
                        ["days"] = StrArr("mon, tue, wed, thu, fri, sat, sun"),
                        ["start"] = Str("HH:mm, 24-hour"),
                        ["end"] = Str("HH:mm, 24-hour"),
                        ["from_home"] = Bool("Worked from home: still busy, but drop-offs/pick-ups whose round trip fits wfh_drive_minutes are allowed"),
                    }, "days", "start", "end"), "All of the member's regular work blocks; [] clears them"),
                }),
            }, "member", "changes"), ProposeMemberUpdate),
        new("propose_settings", "Propose changing household settings: wfh_drive_minutes (longest drop-off/pick-up round trip someone working from home can still drive; 0 = never), travel_buffer_minutes (extra minutes added to each trip), waking_start / waking_end (HH:mm), all_day_is_busy, important_categories, important_lead_days.",
            Obj(new JsonObject
            {
                ["changes"] = Obj(new JsonObject
                {
                    ["wfh_drive_minutes"] = Int("Minutes, round trip"),
                    ["travel_buffer_minutes"] = Int("Minutes"),
                    ["waking_start"] = Str("HH:mm"),
                    ["waking_end"] = Str("HH:mm"),
                    ["all_day_is_busy"] = Bool("All-day events count as busy"),
                    ["important_categories"] = StrArr("Categories always shown as important"),
                    ["important_lead_days"] = Int("Days ahead to show important dates"),
                }),
            }, "changes"), ProposeSettings),
        new("list_holidays", "Holidays and days off in a range (default: the next year), with who is off.",
            Obj(Range()), ListHolidays),
        new("propose_holiday", "Propose a holiday or day off (one day or a range), or change one (pass holiday_id). Every adult and child is off unless listed in not_off: adults who are off have no work hours and skip their repeating work-category events (standing meetings), children who are off skip their repeating supervised events (school, clubs). List in not_off only the people the user said carry on as normal (a parent who still works). For a personal day off (Steve's PTO, a sick day) use only_off instead: just those people are off. For part of one day (a couple of hours of PTO to cover childcare, leaving work early for pick-up) give start_time and end_time: the people off have no work hours and skip repeating work events only in that window. Part-day time off is labelled simply \"Off\" (the name is not shown). A new holiday needs exactly one of them (not_off: [] when everyone is off). When changing a holiday, omit both to keep who is off as it is. Comes back with the care and ride gaps it creates or fixes (e.g. kids off school while both parents work).",
            Obj(new JsonObject
            {
                ["holiday_id"] = Str("To change an existing holiday"),
                ["name"] = Str("e.g. Thanksgiving, Winter break, Teacher work day"),
                ["start"] = Str("First day off, YYYY-MM-DD"),
                ["end"] = Str("Last day off, YYYY-MM-DD (default: same as start)"),
                ["not_off"] = StrArr("Exceptions: members who are NOT off and carry on as normal (IDs, names or aliases; groups listed out). [] when everyone is off."),
                ["only_off"] = StrArr("A personal day off: only these members are off, everyone else carries on as normal (IDs, names or aliases)."),
                ["start_time"] = Str("Part of a day off: when the time off starts, HH:MM (with end_time; start and end on the same day). Omit both for whole days."),
                ["end_time"] = Str("Part of a day off: when the time off ends, HH:MM"),
            }, "name", "start"), ProposeHoliday),
        new("propose_delete_holiday", "Propose removing a holiday.",
            Obj(new JsonObject { ["holiday_id"] = Str("Holiday ID") }, "holiday_id"), a => Proposed(Propose([new Proposal { Type = ProposalTypes.DeleteHoliday, TargetId = S(a, "holiday_id") }]))),
        new("list_proposals", "Proposals and their status: pending, accepted, rejected, auto_accepted, applied (auto mode), reverted, expired, withdrawn, failed. Default: the last 50.",
            Obj(new JsonObject { ["status"] = Str("Only this status") }), ListProposals),
        new("withdraw_proposal", "Cancel one of your own pending proposals.",
            Obj(new JsonObject { ["proposal_id"] = Str("Proposal ID") }, "proposal_id"), WithdrawProposal),

        // ---------------- UI
        new("show_date", "Scroll the calendar to a day in the user's open calendars.",
            Obj(new JsonObject { ["date"] = Str("YYYY-MM-DD") }, "date"), a => Ui("show_date", new JsonObject { ["date"] = HouseholdTime.FormatDate(Reader.Time.Parse(a["date"]!.GetValue<string>())) })),
        new("highlight", "Highlight events and/or free slots in the visible calendar.",
            Obj(new JsonObject
            {
                ["event_ids"] = StrArr("Occurrence or event IDs"),
                ["slots"] = Arr(Obj(new JsonObject { ["start"] = Str("ISO start"), ["end"] = Str("ISO end") }), "Time slots"),
            }), Highlight),
        new("set_filter", "Change the member filter in the calendar. Empty list shows everyone.",
            Obj(new JsonObject { ["members"] = StrArr("Members to show") }), a => Ui("set_filter", new JsonObject { ["members"] = new JsonArray(Reader.ResolveMembers(a["members"]).Select(i => (JsonNode)i).ToArray()) })),
    ];

    // ------------------------------------------------------------------ output helpers

    private static string Out(object value) => JsonSerializer.Serialize(value, Json.Tools);

    private JsonObject OccurrenceJson(Occurrence o, Planner? planner = null, bool full = false)
    {
        var t = store.Time;
        var e = o.Event;
        var j = new JsonObject
        {
            ["occurrence_id"] = o.OccurrenceId,
            ["event_id"] = e.Id,
            ["title"] = e.Title,
            ["start"] = e.AllDay ? HouseholdTime.FormatDate(o.Start) : t.Format(o.Start),
            ["end"] = e.AllDay ? HouseholdTime.FormatDate(o.End.AddDays(-1)) : t.Format(o.End),
            ["members"] = new JsonArray(e.Members.Select(m => (JsonNode)m).ToArray()),
        };
        if (e.AllDay)
        {
            j["all_day"] = true;
            j["busy"] = e.Busy is bool b ? b : planner?.CountsAsBusy(o);
        }
        if (e.Recurrence is not null) j["repeats"] = e.Recurrence;
        if (e.PlaceId is not null) j["location"] = store.GetPlace(e.PlaceId)?.Name ?? e.PlaceId;
        else if (e.Address is not null) j["location"] = e.Address;
        if (e.Kind == EventKind.Care) j["kind"] = "care";
        if (e.Supervised) j["supervised"] = true;
        if (e.KidsAlong) j["kids_along"] = true;
        if (e.Important) j["important"] = true;
        if (e.InFeed is bool feed) j["in_feed"] = feed;
        if (e.Category is not null) j["category"] = e.Category;
        if (e.Transport is not null) j["transport"] = JsonNamingPolicy.SnakeCaseLower.ConvertName(e.Transport.ToString()!);
        if (e.DriverOut is not null) j["driver_out"] = e.DriverOut;
        if (e.DriverBack is not null) j["driver_back"] = e.DriverBack;
        if (!string.IsNullOrEmpty(e.Notes)) j["notes"] = e.Notes;
        if (!string.IsNullOrEmpty(e.FollowUp)) j["follow_up"] = e.FollowUp;
        if (e.RemindMinutes.Count > 0) j["remind_minutes"] = new JsonArray(e.RemindMinutes.Select(m => (JsonNode)m).ToArray());
        if (e.Checklist.Count > 0)
            j["checklist"] = new JsonArray(o.Checklist().Select(c => (JsonNode)new JsonObject { ["id"] = c.Item.Id, ["text"] = c.Item.Text, ["leg"] = c.Item.Leg, ["done"] = c.Done }).ToArray());
        if (planner?.OffFor(o) is { Count: > 0 } off) j["skipped_for_holiday"] = new JsonArray(off.Select(id => (JsonNode)id).ToArray());
        if (planner?.TravelFor(o) is { } travel && (travel.TravelIn > 0 || travel.TravelUnknown))
        {
            j["leave_by"] = t.Format(travel.BusyStart);
            if (travel.TravelUnknown) j["travel_time_unknown"] = true;
        }
        if (full)
        {
            j["source"] = e.Source;
            if (e.SourceRef is not null) j["source_ref"] = e.SourceRef;
            if (e.ParentId is not null) j["exception_of"] = e.ParentId;
            if (e.ExDates.Count > 0) j["cancelled_occurrences"] = new JsonArray(e.ExDates.Select(d => (JsonNode)t.Format(d)).ToArray());
            if (e.TransportNote is not null) j["transport_note"] = e.TransportNote;
            j["created_at"] = t.Format(e.CreatedAt);
            j["updated_at"] = t.Format(e.UpdatedAt);
        }
        return j;
    }

    private JsonObject ProblemJson(Problem p)
    {
        var t = store.Time;
        var j = new JsonObject
        {
            ["kind"] = p.Kind,
            ["start"] = t.Format(p.Start),
            ["end"] = t.Format(p.End),
            ["message"] = p.Message,
            ["members"] = new JsonArray(p.Members.Select(m => (JsonNode)m).ToArray()),
        };
        if (p.Children.Count > 0) j["children"] = new JsonArray(p.Children.Select(m => (JsonNode)m).ToArray());
        if (p.OccurrenceIds.Count > 0) j["events"] = new JsonArray(p.OccurrenceIds.Select(m => (JsonNode)m).ToArray());
        if (p.Leg is not null) j["leg"] = p.Leg;
        if (p.CoveredById is not null) j["covered_by"] = p.CoveredById;
        if (p.Caregivers.Count > 0)
        {
            var free = p.Caregivers.Where(c => c.Free).Select(c => (JsonNode)c.Id).ToArray();
            j["caregivers_free"] = new JsonArray(free);
            j["caregivers_busy"] = new JsonArray(p.Caregivers.Where(c => !c.Free).Select(c => (JsonNode)new JsonObject { ["id"] = c.Id, ["with"] = c.BusyWith }).ToArray());
        }
        if (p.Resolved) { j["resolved"] = true; j["note"] = p.ResolutionNote; }
        return j;
    }

    private JsonObject ProposalJson(Proposal p)
    {
        var j = new JsonObject
        {
            ["proposal_id"] = p.Id,
            ["type"] = p.Type,
            ["status"] = p.Status,
            ["summary"] = p.Summary,
        };
        if (p.CarePlan) j["care_plan"] = true;
        if (p.Reason is not null) j["reason"] = p.Reason;
        if (p.ResultId is not null) j["result_id"] = p.ResultId;
        if (p.Problems.Count > 0) j["new_problems"] = new JsonArray(p.Problems.Select(x => (JsonNode)ProblemJson(x)).ToArray());
        if (p.Fixes.Count > 0) j["fixes"] = new JsonArray(p.Fixes.Select(x => (JsonNode)ProblemJson(x)).ToArray());
        return j;
    }

    private static string? S(JsonObject a, string key) => a[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private List<string>? MemberFilter(JsonObject a, string key = "members")
    {
        var list = Reader.ResolveMembers(a[key]);
        return list.Count == 0 ? null : list;
    }

    // ------------------------------------------------------------------ read tools

    private string GetContext()
    {
        var t = store.Time;
        var s = store.Settings;
        var now = store.Clock.Now;
        return Out(new JsonObject
        {
            ["now"] = t.Format(now),
            ["today"] = $"{now:dddd} {HouseholdTime.FormatDate(now)}",
            ["time_zone"] = s.TimeZone,
            ["household"] = s.HouseholdName,
            ["members"] = new JsonArray(store.Members.Select(m => (JsonNode)new JsonObject
            {
                ["id"] = m.Id,
                ["name"] = m.Name,
                ["aliases"] = new JsonArray(m.Aliases.Select(x => (JsonNode)x).ToArray()),
                ["role"] = m.Role.ToString().ToLowerInvariant(),
                ["can_drive"] = m.CanDrive,
                ["can_stay_alone"] = m.Role == Role.Child ? m.CanStayAlone : null,
                ["birthday"] = m.Birthday?.ToString("yyyy-MM-dd"),
                ["work_hours"] = m.WorkHours.Count == 0 ? null : new JsonArray(m.WorkHours.Select(w => (JsonNode)new JsonObject
                {
                    ["days"] = new JsonArray(w.Days.Select(d => (JsonNode)d.ToString()[..3].ToLowerInvariant()).ToArray()),
                    ["start"] = w.Start.ToString("HH:mm"),
                    ["end"] = w.End.ToString("HH:mm"),
                    ["from_home"] = w.FromHome,
                }).ToArray()),
            }).ToArray()),
            ["places"] = new JsonArray(store.Places.Select(p => (JsonNode)new JsonObject { ["id"] = p.Id, ["name"] = p.Name, ["home"] = p.IsHome ? true : null }).ToArray()),
            ["waking_hours"] = $"{s.WakingStart:HH\\:mm}-{s.WakingEnd:HH\\:mm}",
            ["wfh_drive_minutes"] = s.WfhDriveMinutes,
            ["travel_buffer_minutes"] = s.TravelBufferMinutes,
            ["all_day_is_busy"] = s.AllDayIsBusy,
            ["always_important_categories"] = new JsonArray(s.ImportantCategories.Select(c => (JsonNode)c).ToArray()),
            ["auto_accepted_actions"] = new JsonArray(s.TrustedActions.Select(c => (JsonNode)c).ToArray()),
            ["holidays"] = new JsonArray(store.Holidays.Where(h => h.End >= DateOnly.FromDateTime(now) && h.Start <= DateOnly.FromDateTime(now.AddDays(180)))
                .Select(h => (JsonNode)HolidayJson(h)).ToArray()),
            ["upcoming_events"] = UpcomingOneOffs(now),
            ["repeating_events"] = RepeatingSummary(now),
            ["pending_proposals"] = proposals.List(ProposalStatus.Pending).Count,
            ["notes"] = store.Notes,
        });
    }

    private const int UpcomingDays = 90, UpcomingMax = 60;

    /// <summary>
    /// One line per repeating series with occurrences in the next few months: when it happens, who, where, and
    /// the next date. Single changed occurrences show up in list_events, not here.
    /// </summary>
    private JsonArray RepeatingSummary(DateTime now)
    {
        var series = store.Occurrences(now.Date, now.Date.AddDays(UpcomingDays))
            .Where(o => o.Event.Recurrence is not null && o.End > now)
            .GroupBy(o => o.Event.Id)
            .Select(g => (Event: g.First().Event, Next: g.Min(o => o.Start)))
            .OrderBy(s => s.Event.Start.TimeOfDay).ThenBy(s => s.Event.Title);
        return new JsonArray(series.Select(s =>
        {
            var e = s.Event;
            var j = new JsonObject
            {
                ["event_id"] = e.Id,
                ["title"] = e.Title,
                ["members"] = new JsonArray(e.Members.Select(m => (JsonNode)m).ToArray()),
                ["repeats"] = e.Recurrence,
                ["time"] = e.AllDay ? "all day" : $"{e.Start:HH\\:mm}-{e.End:HH\\:mm}",
                ["next"] = HouseholdTime.FormatDate(s.Next),
            };
            if (e.AllDay) j["busy"] = e.Busy;
            if (e.PlaceId is not null) j["location"] = store.GetPlace(e.PlaceId)?.Name ?? e.PlaceId;
            else if (e.Address is not null) j["location"] = e.Address;
            if (e.Supervised) j["supervised"] = true;
            if (e.Kind == EventKind.Care) j["kind"] = "care";
            return (JsonNode)j;
        }).ToArray());
    }

    /// <summary>
    /// One-off events over the next few months, compact, so the user can mention one by name ("the Rockettes")
    /// without the assistant having to think of searching. Repeating events (school, practice) are left out.
    /// </summary>
    private JsonObject UpcomingOneOffs(DateTime now)
    {
        var t = store.Time;
        var list = store.Occurrences(now.Date, now.Date.AddDays(UpcomingDays))
            .Where(o => o.Event.Recurrence is null && o.Event.ParentId is null && o.End > now)
            .OrderBy(o => o.Start).ToList();
        var items = list.Take(UpcomingMax).Select(o =>
        {
            var e = o.Event;
            var j = new JsonObject
            {
                ["event_id"] = e.Id,
                ["title"] = e.Title,
                ["start"] = e.AllDay ? HouseholdTime.FormatDate(o.Start) : t.Format(o.Start),
                ["end"] = e.AllDay ? HouseholdTime.FormatDate(o.End.AddDays(-1)) : t.Format(o.End),
                ["members"] = new JsonArray(e.Members.Select(m => (JsonNode)m).ToArray()),
            };
            if (e.AllDay)
            {
                j["all_day"] = true;
                j["busy"] = e.Busy; // null: not set yet, ask the user if it matters
            }
            if (e.PlaceId is not null) j["location"] = store.GetPlace(e.PlaceId)?.Name ?? e.PlaceId;
            else if (e.Address is not null) j["location"] = e.Address;
            return (JsonNode)j;
        }).ToArray();
        var result = new JsonObject { ["days"] = UpcomingDays, ["events"] = new JsonArray(items) };
        if (list.Count > UpcomingMax) result["more"] = $"{list.Count - UpcomingMax} more one-off events in this window: use list_events or search_events.";
        return result;
    }

    private string ListEvents(JsonObject a)
    {
        var (from, to) = Reader.ReadRange(a);
        var members = MemberFilter(a);
        var category = S(a, "category")?.ToLowerInvariant();
        var planner = Planner.For(store, from, to);
        var list = planner.Occurrences
            .Where(o => o.Start < to && o.End > from)
            .Where(o => members is null || o.Event.Members.Any(members.Contains))
            .Where(o => category is null || o.Event.Category == category)
            .Take(500)
            .Select(o => (JsonNode)OccurrenceJson(o, planner)).ToArray();
        return Out(new JsonObject { ["count"] = list.Length, ["events"] = new JsonArray(list) });
    }

    private string GetEvent(JsonObject a)
    {
        var id = S(a, "event_id") ?? throw new StoreException("event_id is required.");
        var occ = store.GetOccurrence(id) ?? throw new StoreException($"Unknown event '{id}'.");
        var planner = Planner.For(store, occ.Start.Date, occ.End.Date.AddDays(1));
        return Out(OccurrenceJson(occ, planner, full: true));
    }

    private string SearchEvents(JsonObject a)
    {
        var text = S(a, "text")?.Trim() ?? throw new StoreException("text is required.");
        var now = store.Clock.Now.Date;
        var from = a["from"] is null ? now.AddYears(-1) : Reader.ReadRange(a).From;
        var to = a["to"] is null ? now.AddYears(1) : Reader.ReadRange(a).To;
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var places = store.Places.ToDictionary(p => p.Id, p => p.Name);
        var hits = store.Occurrences(from, to).Where(o =>
        {
            var hay = $"{o.Event.Title} {o.Event.Notes} {o.Event.Address} {(o.Event.PlaceId is { } pid && places.TryGetValue(pid, out var pn) ? pn : "")}";
            return words.All(w => hay.Contains(w, StringComparison.OrdinalIgnoreCase));
        }).Take(100).Select(o => (JsonNode)OccurrenceJson(o)).ToArray();
        return Out(new JsonObject { ["count"] = hits.Length, ["events"] = new JsonArray(hits) });
    }

    private string FindFreeTime(JsonObject a)
    {
        var (from, to) = Reader.ReadRange(a);
        Planner.CheckFreeTimeRange(from, to);
        var members = Reader.ResolveMembers(a["members"]);
        if (members.Count == 0) throw new StoreException("members is required.");
        var min = a["min_duration"]?.GetValue<int>() ?? 30;
        TimeOnly? ws = null, we = null;
        if (S(a, "within_hours") is { } hours)
        {
            var parts = hours.Split('-');
            if (parts.Length != 2 || !TimeOnly.TryParse(parts[0], out var s1) || !TimeOnly.TryParse(parts[1], out var e1))
                throw new StoreException("within_hours must look like 17:00-21:00.");
            (ws, we) = (s1, e1);
        }
        var t = store.Time;
        var slots = Planner.For(store, from, to).FreeTime(members, TimeSpan.FromMinutes(min), ws, we);
        return Out(new JsonObject
        {
            ["members"] = new JsonArray(members.Select(m => (JsonNode)m).ToArray()),
            ["slots"] = new JsonArray(slots.Take(200).Select(s => (JsonNode)new JsonObject { ["start"] = t.Format(s.Start), ["end"] = t.Format(s.End), ["minutes"] = s.Minutes }).ToArray()),
        });
    }

    private string FindConflicts(JsonObject a)
    {
        var (from, to) = Reader.ReadRange(a);
        var kinds = a["kinds"] is JsonArray k ? k.Select(n => n!.GetValue<string>()).ToList() : null;
        var problems = Planner.For(store, from, to).Problems(kinds, MemberFilter(a));
        return Out(new JsonObject { ["count"] = problems.Count, ["problems"] = new JsonArray(problems.Select(p => (JsonNode)ProblemJson(p)).ToArray()) });
    }

    private string FindCareGaps(JsonObject a)
    {
        var (from, to) = Reader.ReadRange(a);
        var gaps = Planner.For(store, from, to).CareGaps(MemberFilter(a, "children"));
        return Out(new JsonObject { ["count"] = gaps.Count(g => !g.Resolved), ["gaps"] = new JsonArray(gaps.Select(p => (JsonNode)ProblemJson(p)).ToArray()) });
    }

    private string GetCoverage(JsonObject a)
    {
        var (from, to) = Reader.ReadRange(a, defaultDays: 1);
        var t = store.Time;
        var segments = Planner.For(store, from, to).Coverage(MemberFilter(a, "children"));
        return Out(new JsonObject
        {
            ["segments"] = new JsonArray(segments.Select(s => (JsonNode)new JsonObject
            {
                ["child"] = s.Child,
                ["start"] = t.Format(s.Start),
                ["end"] = t.Format(s.End),
                ["covered_by"] = s.Gap ? null : new JsonArray(s.CoveredBy.Select(c => (JsonNode)c).ToArray()),
                ["gap"] = s.Gap ? true : null,
            }).ToArray()),
        });
    }

    private List<Proposal> ReadChangeSet(JsonObject a)
    {
        var reader = Reader;
        var list = new List<Proposal>();
        if (a["events"] is JsonArray events)
            foreach (var d in events.OfType<JsonObject>())
                list.Add(new Proposal { Id = $"c{list.Count}", Type = ProposalTypes.CreateEvent, Draft = reader.ReadEvent(d) });
        if (a["updates"] is JsonArray updates)
            foreach (var u in updates.OfType<JsonObject>())
                list.Add(new Proposal
                {
                    Id = $"c{list.Count}", Type = ProposalTypes.UpdateEvent, TargetId = S(u, "event_id") ?? throw new StoreException("event_id is required."),
                    Scope = S(u, "scope") ?? "occurrence", Changes = reader.ReadChanges(u["changes"] as JsonObject ?? []),
                });
        if (a["deletes"] is JsonArray deletes)
            foreach (var d in deletes.OfType<JsonObject>())
                list.Add(new Proposal { Id = $"c{list.Count}", Type = ProposalTypes.DeleteEvent, TargetId = S(d, "event_id"), Scope = S(d, "scope") ?? "occurrence" });
        foreach (var p in list)
            if (p.Draft is not null) store.ValidateEvent(p.Draft);
        return list;
    }

    private string CheckDraft(JsonObject a)
    {
        var set = ReadChangeSet(a);
        if (set.Count == 0) throw new StoreException("Give events, updates or deletes to check.");
        var result = proposals.Check(set);
        return Out(new JsonObject
        {
            ["new_problems"] = new JsonArray(result.NewProblems.Select(p => (JsonNode)ProblemJson(p)).ToArray()),
            ["fixes"] = new JsonArray(result.Fixed.Select(p => (JsonNode)ProblemJson(p)).ToArray()),
            ["ok"] = result.NewProblems.Count == 0,
        });
    }

    private string ListPlaces() => Out(new JsonObject
    {
        ["places"] = new JsonArray(store.Places.Select(p => (JsonNode)new JsonObject
        {
            ["id"] = p.Id,
            ["name"] = p.Name,
            ["address"] = p.Address,
            ["home"] = p.IsHome ? true : null,
            ["travel_from_home"] = p.TravelFromHome,
            ["travel_to"] = p.TravelTo.Count == 0 ? null : JsonSerializer.SerializeToNode(p.TravelTo),
        }).ToArray()),
    });

    private string GetTravelTime(JsonObject a)
    {
        var reader = Reader;
        var from = S(a, "from") is { } f ? reader.RequirePlace(f) : store.Home.Id;
        var to = reader.RequirePlace(S(a, "to") ?? throw new StoreException("to is required."));
        var now = store.Clock.Now;
        var est = Planner.For(store, now, now.AddDays(1)).Travel(from, to);
        return Out(new JsonObject { ["from"] = from, ["to"] = to, ["minutes"] = est.Minutes, ["source"] = est.Source });
    }

    private string Upcoming(JsonObject a)
    {
        var days = a["days"]?.GetValue<int>() ?? 7;
        var now = store.Clock.Now;
        var members = MemberFilter(a);
        var planner = Planner.For(store, now, now.Date.AddDays(days + 1));
        if (a["important_only"]?.GetValue<bool>() == true)
            return ImportantJson(planner.ImportantDates(now, members));
        var list = planner.Occurrences.Where(o => o.End > now && o.Start < planner.To)
            .Where(o => members is null || o.Event.Members.Any(members.Contains))
            .Take(300).Select(o => (JsonNode)OccurrenceJson(o, planner)).ToArray();
        return Out(new JsonObject { ["now"] = store.Time.Format(now), ["events"] = new JsonArray(list) });
    }

    private string ImportantDates(JsonObject a)
    {
        var (from, to) = Reader.ReadRange(a, defaultDays: 31);
        return ImportantJson(Planner.For(store, from, to).ImportantDates(store.Clock.Now, MemberFilter(a)));
    }

    private string ImportantJson(List<ImportantDate> dates) => Out(new JsonObject
    {
        ["dates"] = new JsonArray(dates.Select(d => (JsonNode)new JsonObject
        {
            ["date"] = HouseholdTime.FormatDate(d.Date),
            ["title"] = d.Title,
            ["kind"] = d.Kind,
            ["members"] = new JsonArray(d.Members.Select(m => (JsonNode)m).ToArray()),
            ["occurrence_id"] = d.OccurrenceId,
            ["days_away"] = d.DaysAway,
        }).ToArray()),
    });

    private string ListChanges(JsonObject a)
    {
        DateTime? from = a["from"] is null ? null : Reader.ReadRange(a).From;
        DateTime? to = a["to"] is null ? null : Reader.ReadRange(a).To;
        Actor? actor = S(a, "actor") switch { "user" => Actor.User, "assistant" => Actor.Assistant, null => null, var x => throw new StoreException($"actor must be user or assistant, not '{x}'.") };
        var members = MemberFilter(a);
        var eventId = S(a, "event_id") is { } eid ? Occurrence.ParseId(eid).EventId : null;
        var limit = a["limit"]?.GetValue<int>() ?? 50;
        var t = store.Time;
        var changes = store.Changes(from, to, actor, eventId, limit: members is null ? limit : 1000)
            .Where(c => members is null || members.Any(m => (c.Before ?? "").Contains($"\"{m}\"") || (c.After ?? "").Contains($"\"{m}\"") || c.EntityId == m))
            .Take(limit)
            .Select(c => (JsonNode)new JsonObject
            {
                ["change_id"] = c.Seq,
                ["at"] = t.Format(c.At),
                ["actor"] = c.Actor.ToString().ToLowerInvariant(),
                ["entity"] = c.Entity,
                ["id"] = c.EntityId,
                ["action"] = c.Action,
                ["summary"] = c.Summary,
                ["undone"] = c.Undone ? true : null,
            }).ToArray();
        return Out(new JsonObject { ["changes"] = new JsonArray(changes) });
    }

    // ------------------------------------------------------------------ write tools

    private string Proposed(List<Proposal> list) => Out(new JsonObject
    {
        ["proposals"] = new JsonArray(list.Select(p => (JsonNode)ProposalJson(p)).ToArray()),
        ["note"] = (list.Any(p => p.Status == ProposalStatus.Applied), list.Any(p => p.Status == ProposalStatus.Pending)) switch
        {
            (true, true) => "Auto mode: the applied ones are on the calendar now (the user can revert them); the care plans wait for the user to review.",
            (true, false) => "Auto mode: applied, it's on the calendar now. The card shows the change with Revert; you'll get a notice if the user reverts it.",
            (false, true) => "Waiting for the user to review in the app. You'll get a notice when they do, or call list_proposals.",
            _ => null,
        },
    });

    private static Proposal FromDraftMeta(Proposal p, JsonObject d)
    {
        p.SourceSnippet = S(d, "source_snippet");
        p.Confidence = S(d, "confidence");
        if (d["uncertain_members"] is JsonArray u) p.UncertainMembers = u.Select(n => n!.GetValue<string>()).ToList();
        p.Pointers = Strings(d, "pointers");
        p.AfterAccept = Strings(d, "after_accept", 3);
        return p;
    }

    private string ProposeEvents(JsonObject a)
    {
        var reader = Reader;
        if (a["events"] is not JsonArray events || events.Count == 0) throw new StoreException("events is required.");
        var list = events.OfType<JsonObject>().Select(d =>
        {
            var p = FromDraftMeta(new Proposal { Type = ProposalTypes.CreateEvent, Draft = reader.ReadEvent(d) }, d);
            p.UncertainMembers = p.UncertainMembers.Select(reader.ResolveMember).ToList();
            return p;
        }).ToList();
        return Proposed(Propose(list));
    }

    private string ProposeUpdate(JsonObject a)
    {
        var p = new Proposal
        {
            Type = ProposalTypes.UpdateEvent,
            TargetId = S(a, "event_id") ?? throw new StoreException("event_id is required."),
            Scope = S(a, "scope") ?? "occurrence",
            Changes = Reader.ReadChanges(a["changes"] as JsonObject ?? throw new StoreException("changes is required.")),
        };
        return Proposed(Propose([p]));
    }

    private string ProposeDelete(JsonObject a)
    {
        var ids = a["event_ids"] as JsonArray ?? throw new StoreException("event_ids is required.");
        var scope = S(a, "scope") ?? "occurrence";
        var list = ids.Select(n => new Proposal { Type = ProposalTypes.DeleteEvent, TargetId = n!.GetValue<string>(), Scope = scope }).ToList();
        if (list.Count > 10 && list.Count > 0) list.ForEach(p => p.Confidence = $"Part of a bulk delete of {list.Count} events");
        return Proposed(Propose(list));
    }

    private string ProposeCarePlan(JsonObject a)
    {
        var reader = Reader;
        var plan = a["plan"] as JsonObject ?? throw new StoreException("plan is required.");
        var gap = a["gap"] as JsonObject;
        Proposal p;
        switch (S(plan, "type"))
        {
            case "care_event":
                {
                    var d = plan["event"] as JsonObject ?? throw new StoreException("plan.event is required for care_event.");
                    d = (JsonObject)d.DeepClone();
                    d["kind"] ??= "care";
                    if (d["start"] is null && gap?["start"] is { } gs) d["start"] = gs.DeepClone();
                    if (d["end"] is null && gap?["end"] is { } ge) d["end"] = ge.DeepClone();
                    d["title"] ??= "Childcare";
                    p = FromDraftMeta(new Proposal { Type = ProposalTypes.CreateEvent, Draft = reader.ReadEvent(d) }, d);
                    break;
                }
            case "update_event":
                p = new Proposal
                {
                    Type = ProposalTypes.UpdateEvent,
                    TargetId = S(plan, "event_id") ?? throw new StoreException("plan.event_id is required for update_event."),
                    Scope = S(plan, "scope") ?? "occurrence",
                    Changes = reader.ReadChanges(plan["changes"] as JsonObject ?? throw new StoreException("plan.changes is required.")),
                };
                break;
            case "accept_gap":
                if (gap is null) throw new StoreException("gap (children, start, end) is required to accept it.");
                p = new Proposal
                {
                    Type = ProposalTypes.AcceptGap,
                    Gap = new AcceptedGap
                    {
                        Children = reader.ResolveMembers(gap["children"]),
                        Start = reader.Time.Parse(gap["start"], "gap.start"),
                        End = reader.Time.Parse(gap["end"], "gap.end"),
                        Note = S(plan, "note") ?? "",
                    },
                };
                break;
            default:
                throw new StoreException("plan.type must be care_event, update_event or accept_gap.");
        }
        p.CarePlan = true;
        p.UserSpecified = a["user_specified"] is JsonValue us && us.TryGetValue<bool>(out var u) && u;
        return Proposed(Propose([p]));
    }

    private string ProposePlace(JsonObject a) => Proposed(Propose([new Proposal
    {
        Type = ProposalTypes.Place,
        Place = new Place { Name = S(a, "name") ?? "", Address = S(a, "address"), TravelFromHome = a["travel_from_home"]?.GetValue<int>() },
    }]));

    private string ProposeNote(JsonObject a) => Proposed(Propose([new Proposal { Type = ProposalTypes.Note, Note = S(a, "text") }]));

    private string ProposeMember(JsonObject a) => Proposed(Propose([new Proposal { Type = ProposalTypes.Member, Member = Reader.ReadMember(a) }]));

    private string ProposeMemberUpdate(JsonObject a)
    {
        var id = Reader.ResolveMember(S(a, "member") ?? throw new StoreException("member is required."));
        var input = a["changes"] as JsonObject ?? throw new StoreException("changes is required.");
        var changes = new JsonObject();
        foreach (var (key, value) in input)
        {
            var camel = Json.ToCamel(key);
            changes[camel] = camel switch
            {
                "role" => value?.GetValue<string>().Trim().ToLowerInvariant(),
                "workHours" => new JsonArray((value as JsonArray ?? throw new StoreException("work_hours must be a list.")).Select(b => (JsonNode)WorkBlockJson(b as JsonObject)).ToArray()),
                _ => value?.DeepClone(),
            };
        }
        return Proposed(Propose([new Proposal { Type = ProposalTypes.UpdateMember, TargetId = id, Changes = changes }]));
    }

    private static readonly Dictionary<string, string> DayNames = Enum.GetValues<DayOfWeek>()
        .SelectMany(d => new[] { d.ToString(), d.ToString()[..3], d.ToString()[..2] }.Select(k => (Key: k.ToLowerInvariant(), Day: d.ToString().ToLowerInvariant())))
        .DistinctBy(x => x.Key).ToDictionary(x => x.Key, x => x.Day);

    private static JsonObject WorkBlockJson(JsonObject? b)
    {
        if (b is null) throw new StoreException("Each work block needs days, start and end.");
        var days = (b["days"] as JsonArray ?? throw new StoreException("A work block needs days."))
            .Select(d => DayNames.TryGetValue(d!.GetValue<string>().Trim().ToLowerInvariant(), out var n) ? n : throw new StoreException($"Unknown day '{d}'.")).Distinct();
        return new JsonObject
        {
            ["days"] = new JsonArray(days.Select(d => (JsonNode)d).ToArray()),
            ["start"] = Clock(b["start"], "start"),
            ["end"] = Clock(b["end"], "end"),
            ["fromHome"] = b["from_home"] is JsonValue v && v.TryGetValue<bool>(out var fh) && fh,
        };
    }

    private static string Clock(JsonNode? node, string name) =>
        TimeOnly.TryParse(node?.GetValue<string>() ?? throw new StoreException($"'{name}' is required."), System.Globalization.CultureInfo.InvariantCulture, out var t)
            ? t.ToString("HH:mm:ss") : throw new StoreException($"'{name}' must be a time like 08:30.");

    private string ProposeSettings(JsonObject a)
    {
        var input = a["changes"] as JsonObject ?? throw new StoreException("changes is required.");
        var changes = new JsonObject();
        foreach (var (key, value) in input)
        {
            var camel = Json.ToCamel(key);
            changes[camel] = camel is "wakingStart" or "wakingEnd" ? Clock(value, key) : value?.DeepClone();
        }
        return Proposed(Propose([new Proposal { Type = ProposalTypes.UpdateSettings, Changes = changes }]));
    }

    private JsonObject HolidayJson(Holiday h) => new()
    {
        ["holiday_id"] = h.Id,
        ["name"] = h.Name,
        ["start"] = h.Start.ToString("yyyy-MM-dd"),
        ["end"] = h.End.ToString("yyyy-MM-dd"),
        ["off"] = new JsonArray(h.Off.Select(id => (JsonNode)id).ToArray()),
        ["not_off"] = new JsonArray(store.Members.Where(m => m.Role is Role.Adult or Role.Child && !h.Off.Contains(m.Id)).Select(m => (JsonNode)m.Id).ToArray()),
        ["start_time"] = h.StartTime?.ToString("HH:mm"),
        ["end_time"] = h.EndTime?.ToString("HH:mm"),
    };

    private string ListHolidays(JsonObject a)
    {
        var (from, to) = a["from"] is null && a["to"] is null ? (store.Clock.Now.Date, store.Clock.Now.Date.AddYears(1)) : Reader.ReadRange(a);
        var list = store.Holidays.Where(h => h.End >= DateOnly.FromDateTime(from) && h.Start < DateOnly.FromDateTime(to)).Select(h => (JsonNode)HolidayJson(h)).ToArray();
        return Out(new JsonObject { ["holidays"] = new JsonArray(list) });
    }

    private string ProposeHoliday(JsonObject a)
    {
        static DateOnly Day(string? s, string name) =>
            DateOnly.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : throw new StoreException($"'{name}' must be a date like 2026-11-26.");
        if (a["off"] is not null)
            throw new StoreException("'off' isn't a parameter: everyone is off by default. List the people who carry on as normal in not_off, or use only_off for a personal day off.");
        if (a["not_off"] is not null && a["only_off"] is not null)
            throw new StoreException("Give not_off (a family holiday with exceptions) or only_off (a personal day off), not both.");
        var start = Day(S(a, "start"), "start");
        var id = S(a, "holiday_id");
        var existing = id is null ? null : store.Holidays.FirstOrDefault(x => x.Id == id) ?? throw new StoreException($"Unknown holiday '{id}'.");
        if (existing is null && a["not_off"] is null && a["only_off"] is null)
            throw new StoreException("Say who is off: not_off for a holiday everyone has ([] if nobody carries on as normal), or only_off for a personal day off.");
        var family = store.Members.Where(m => m.Role is Role.Adult or Role.Child).Select(m => m.Id).ToList();
        List<string> off;
        if (a["only_off"] is not null)
        {
            off = Reader.ResolveMembers(a["only_off"]);
            if (off.Count == 0) throw new StoreException("only_off needs at least one member.");
        }
        else if (a["not_off"] is null && existing is not null) off = existing.Off.ToList();
        else
        {
            var notOff = Reader.ResolveMembers(a["not_off"]);
            off = family.Where(m => !notOff.Contains(m)).ToList();
        }
        // Times: given ones win; a change that gives neither keeps the existing ones (unless it now spans days).
        TimeOnly? startTime = null, endTime = null;
        if (a["start_time"] is not null || a["end_time"] is not null)
        {
            startTime = TimeOnly.Parse(Clock(a["start_time"], "start_time"), System.Globalization.CultureInfo.InvariantCulture);
            endTime = TimeOnly.Parse(Clock(a["end_time"], "end_time"), System.Globalization.CultureInfo.InvariantCulture);
        }
        var end = S(a, "end") is { } e ? Day(e, "end") : start;
        if (startTime is null && existing is { IsPartial: true } && end == start) (startTime, endTime) = (existing.StartTime, existing.EndTime);
        var h = new Holiday
        {
            Id = id ?? "",
            Name = S(a, "name") ?? "",
            Start = start,
            End = end,
            Off = off,
            StartTime = startTime,
            EndTime = endTime,
        };
        return Proposed(Propose([new Proposal { Type = ProposalTypes.Holiday, Holiday = h }]));
    }

    private string ListProposals(JsonObject a)
    {
        var list = proposals.List(S(a, "status")).OrderByDescending(p => p.CreatedAt).Take(50).Select(p => (JsonNode)ProposalJson(p)).ToArray();
        return Out(new JsonObject { ["proposals"] = new JsonArray(list) });
    }

    private string WithdrawProposal(JsonObject a) =>
        Out(ProposalJson(proposals.Withdraw(S(a, "proposal_id") ?? throw new StoreException("proposal_id is required."))));

    // ------------------------------------------------------------------ UI tools

    private string Ui(string type, JsonObject payload)
    {
        UiCommand?.Invoke(type, payload);
        return Out(new JsonObject { ["ok"] = true, ["sent_to"] = "open calendars" });
    }

    private string Highlight(JsonObject a)
    {
        var t = Reader.Time;
        var payload = new JsonObject
        {
            ["eventIds"] = a["event_ids"]?.DeepClone() ?? new JsonArray(),
            ["slots"] = new JsonArray((a["slots"] as JsonArray ?? []).OfType<JsonObject>().Select(s => (JsonNode)new JsonObject
            {
                ["start"] = t.Parse(s["start"], "start").ToString("yyyy-MM-dd'T'HH:mm:ss"),
                ["end"] = t.Parse(s["end"], "end").ToString("yyyy-MM-dd'T'HH:mm:ss"),
            }).ToArray()),
        };
        return Ui("highlight", payload);
    }
}
