namespace Homebase.Core;

/// <summary>
/// Friend: someone outside the household (a friend, a neighbour, the kids' friends) who can be named in events. They
/// never cover children or drive them, and their calendar isn't tracked, so they're never double-booked.
/// </summary>
public enum Role { Adult, Child, Caregiver, Friend }

public enum EventKind { Normal, Care }

public enum Transport { NeedsRide, Self, Arranged }

public enum Actor { User, Assistant }

/// <summary>A regular weekly block of work hours. Counts as busy, working from home included.</summary>
public sealed class WorkBlock
{
    public List<DayOfWeek> Days { get; set; } = [];
    public TimeOnly Start { get; set; }
    public TimeOnly End { get; set; }
    /// <summary>Worked from home: still busy, but short drives (see <see cref="HouseholdSettings.WfhDriveMinutes"/>) fit in.</summary>
    public bool FromHome { get; set; }
}

public sealed class Member
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> Aliases { get; set; } = [];
    public string Color { get; set; } = "#2457d6";
    public Role Role { get; set; }
    public DateOnly? Birthday { get; set; }
    public List<WorkBlock> WorkHours { get; set; } = [];
    public bool CanStayAlone { get; set; }
    public bool CanDrive { get; set; }
}

public sealed class Place
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Address { get; set; }
    public bool IsHome { get; set; }
    /// <summary>Manual estimate in minutes from home.</summary>
    public int? TravelFromHome { get; set; }
    /// <summary>Known times in minutes to other places, by place ID.</summary>
    public Dictionary<string, int> TravelTo { get; set; } = [];
}

public sealed class CalendarEvent
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public List<string> Members { get; set; } = [];
    /// <summary>Household wall-clock time. All-day events run from midnight to midnight (end exclusive).</summary>
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public bool AllDay { get; set; }
    /// <summary>
    /// For all-day events: true when the members are out or unavailable all day (a trip, a conference, "Grandma
    /// away"), false when it's only a marker and they're around as usual. Null (older events) falls back to the
    /// household's AllDayIsBusy setting. Timed events are always busy.
    /// </summary>
    public bool? Busy { get; set; }
    /// <summary>iCalendar RRULE value, without the "RRULE:" prefix.</summary>
    public string? Recurrence { get; set; }
    /// <summary>Original start times of cancelled or overridden occurrences.</summary>
    public List<DateTime> ExDates { get; set; } = [];
    /// <summary>Set on an edited single occurrence of a series.</summary>
    public string? ParentId { get; set; }
    public DateTime? OriginalStart { get; set; }
    public string? PlaceId { get; set; }
    public string? Address { get; set; }
    public int? TravelIn { get; set; }
    public int? TravelOut { get; set; }
    public EventKind Kind { get; set; }
    public bool Supervised { get; set; }
    public bool KidsAlong { get; set; }
    public Transport? Transport { get; set; }
    public string? TransportNote { get; set; }
    public string? DriverOut { get; set; }
    public string? DriverBack { get; set; }
    public string? Notes { get; set; }
    /// <summary>
    /// What the assistant still asked about when it proposed this ("What time does it end?"): set when it proposed
    /// with details missing or guessed. The calendar marks the event until it's cleared, by the assistant once the
    /// answer is in, or by the user from the event sheet.
    /// </summary>
    public string? FollowUp { get; set; }
    /// <summary>Things to bring or do before leaving home (<see cref="ChecklistItem.Out"/>) and before leaving the place
    /// (<see cref="ChecklistItem.Back"/>), e.g. goggles and towel; the wet kit bag.</summary>
    public List<ChecklistItem> Checklist { get; set; } = [];
    /// <summary>Ticked items: the item ID, or for a repeating event "yyyyMMddTHHmm/itemId" (per occurrence), so
    /// each week starts unticked. Changed only by <see cref="CalendarStore.TickChecklist"/>.</summary>
    public List<string> Checked { get; set; } = [];
    public string? Category { get; set; }
    public bool Important { get; set; }
    /// <summary>
    /// Whether the event goes on the calendar subscription feed. Null: yes, except repeating supervised events
    /// (school, camp, coached practice), which are routine. An edited occurrence follows its series unless set.
    /// </summary>
    public bool? InFeed { get; set; }
    public List<int> RemindMinutes { get; set; } = [];
    public string Source { get; set; } = "manual";
    public string? SourceRef { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public bool HasLocation => PlaceId is not null || !string.IsNullOrWhiteSpace(Address);
    public TimeSpan Duration => End - Start;
}

/// <summary>One thing on an event's checklist.</summary>
public sealed class ChecklistItem
{
    public const string Out = "out";
    public const string Back = "back";

    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary><see cref="Out"/>: before leaving home. <see cref="Back"/>: before leaving the place.</summary>
    public string Leg { get; set; } = Out;
}

/// <summary>A care gap the user deliberately accepted, with a reason.</summary>
public sealed class AcceptedGap
{
    public string Id { get; set; } = "";
    public List<string> Children { get; set; } = [];
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public string Note { get; set; } = "";
}

/// <summary>
/// A holiday or day off, over one or more whole days, or part of one day (<see cref="StartTime"/>–<see cref="EndTime"/>,
/// e.g. two hours of PTO to cover childcare). Members in <see cref="Off"/> are off: their work hours don't apply
/// then, and children skip their repeating supervised events (school, clubs). Anyone not listed carries on as normal.
/// </summary>
public sealed class Holiday
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public DateOnly Start { get; set; }
    /// <summary>Last day off, inclusive.</summary>
    public DateOnly End { get; set; }
    public List<string> Off { get; set; } = [];
    /// <summary>Part of a day off: from this time on the (single) day. Null with <see cref="EndTime"/> for whole days.</summary>
    public TimeOnly? StartTime { get; set; }
    public TimeOnly? EndTime { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsPartial => StartTime is not null && EndTime is not null;

    /// <summary>The name part-day time off always has: it's labelled simply "Off", not as a holiday.</summary>
    public const string OffName = "Off";

    public bool Covers(DateTime day) => DateOnly.FromDateTime(day) >= Start && DateOnly.FromDateTime(day) <= End;

    /// <summary>"Tue 17 Nov", "Tue 17 Nov-Wed 18 Nov" or, for part of a day, "Tue 17 Nov 3–5pm".</summary>
    public string WhenText()
    {
        if (IsPartial) { var d = Start.ToDateTime(TimeOnly.MinValue); return TimeText.DayRange(d + StartTime!.Value.ToTimeSpan(), d + EndTime!.Value.ToTimeSpan()); }
        return Start == End ? $"{Start:ddd d MMM}" : $"{Start:ddd d MMM}-{End:ddd d MMM}";
    }

    /// <summary>The time off on this day: the whole day, or the part-day window. Null when the day isn't covered.</summary>
    public (DateTime Start, DateTime End)? WindowOn(DateTime day)
    {
        if (!Covers(day)) return null;
        var d = day.Date;
        return IsPartial ? (d + StartTime!.Value.ToTimeSpan(), d + EndTime!.Value.ToTimeSpan()) : (d, d.AddDays(1));
    }
}

/// <summary>
/// A conflict or ride problem someone looked at and said is fine (an overlap, a busy driver...). Matched by kind,
/// the events involved (whole series) and the leg; <see cref="Date"/> limits it to one day, null means every time.
/// </summary>
public sealed class AcceptedProblem
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";
    /// <summary>Event (series) IDs involved, sorted.</summary>
    public List<string> EventIds { get; set; } = [];
    public string? Leg { get; set; }
    public DateOnly? Date { get; set; }
    public string Note { get; set; } = "";
}

public sealed class HouseholdSettings
{
    public string HouseholdName { get; set; } = "Our family";
    public string TimeZone { get; set; } = TimeZoneInfo.Local.Id;
    public TimeOnly WakingStart { get; set; } = new(8, 0);
    public TimeOnly WakingEnd { get; set; } = new(21, 0);
    public List<string> ImportantCategories { get; set; } = ["medical", "travel"];
    public int ImportantLeadDays { get; set; } = 14;
    public int ProposalExpiryDays { get; set; } = 14;
    /// <summary>Action types that skip review: "event_notes", "event_important".</summary>
    public List<string> TrustedActions { get; set; } = [];
    public int TravelBufferMinutes { get; set; }
    /// <summary>Someone working from home can step out to drive a drop-off or pick-up whose round trip is at most this long. 0 = never.</summary>
    public int WfhDriveMinutes { get; set; } = 20;
    public int PreviousLocationWindowMinutes { get; set; } = 60;
    public bool AllDayIsBusy { get; set; }
    public bool OnboardingDone { get; set; }

    public static readonly string[] TrustableActions = ["event_notes", "event_important"];
}

/// <summary>One concrete occurrence of an event (recurrences expanded).</summary>
public sealed record Occurrence(string OccurrenceId, CalendarEvent Event, DateTime Start, DateTime End)
{
    public bool IsRecurring => Event.Recurrence is not null;
    public string EventId => Event.Id;

    /// <summary>The key a ticked checklist item is kept under for this occurrence (see <see cref="CalendarEvent.Checked"/>).</summary>
    public string CheckKey(string itemId) => Event.Recurrence is null ? itemId : $"{Start:yyyyMMddTHHmm}/{itemId}";

    /// <summary>This occurrence's checklist (one leg, or both), each with whether it's ticked.</summary>
    public List<(ChecklistItem Item, bool Done)> Checklist(string? leg = null) =>
        Event.Checklist.Where(i => leg is null || i.Leg == leg).Select(i => (i, Event.Checked.Contains(CheckKey(i.Id)))).ToList();

    public static string MakeId(CalendarEvent e, DateTime start) =>
        e.Recurrence is null ? e.Id : $"{e.Id}@{start:yyyyMMddTHHmm}";

    /// <summary>Splits "evt@20261115T0900" into the event ID and the occurrence's original start.</summary>
    public static (string EventId, DateTime? Start) ParseId(string occurrenceId)
    {
        var at = occurrenceId.IndexOf('@');
        if (at < 0) return (occurrenceId, null);
        var stamp = occurrenceId[(at + 1)..];
        return DateTime.TryParseExact(stamp, "yyyyMMddTHHmm", null, System.Globalization.DateTimeStyles.None, out var d)
            ? (occurrenceId[..at], d)
            : throw new StoreException($"Bad occurrence ID '{occurrenceId}'.");
    }
}

public sealed class StoreException(string message) : Exception(message);

public sealed class ChangeEntry
{
    public long Seq { get; set; }
    public DateTime At { get; set; }
    /// <summary>Whether the person or their assistant made the change; <see cref="UserId"/> says which person.</summary>
    public Actor Actor { get; set; }
    /// <summary>The signed-in user the change was made for (null: the system, or before accounts existed).</summary>
    public long? UserId { get; set; }
    /// <summary>member, place, event, gap, notes, settings, proposal</summary>
    public string Entity { get; set; } = "";
    public string EntityId { get; set; } = "";
    /// <summary>create, update, delete, undo</summary>
    public string Action { get; set; } = "";
    public string Summary { get; set; } = "";
    public string? Before { get; set; }
    public string? After { get; set; }
    public bool Undone { get; set; }
}
