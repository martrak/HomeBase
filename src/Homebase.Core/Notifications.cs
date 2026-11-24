namespace Homebase.Core;

/// <summary>
/// A notification due for one person. <see cref="Key"/> makes it once-only (the sender records it); a
/// <see cref="Silent"/> one is only recorded, so an empty morning isn't asked about again all morning.
/// </summary>
public sealed record Notice(string Key, string Title, string Body, string Tag, int TtlSeconds, bool Urgent = false, bool Silent = false);

/// <summary>
/// What a person's phone should be told now: the morning summary of today, "leave in 15 minutes" (with what's left on
/// the event's checklist) and, when the event has a "before leaving the place" list, a reminder before it ends.
/// </summary>
public static class Notifications
{
    /// <summary>How long after its time a morning summary still goes out (the PC was asleep, the app restarting).</summary>
    public static readonly TimeSpan MorningGrace = TimeSpan.FromHours(3);

    private const int MaxLines = 8;

    /// <summary>
    /// The notices due at <paramref name="now"/> (household wall-clock time) for the account linked to
    /// <paramref name="memberId"/> (null: not linked, so the morning covers everyone and there are no leave reminders).
    /// </summary>
    public static List<Notice> Due(CalendarStore store, DateTime now, string? memberId, TimeOnly? morningAt, int? leaveMinutes)
    {
        var list = new List<Notice>();
        if (morningAt is { } at && now.TimeOfDay >= at.ToTimeSpan() && now.TimeOfDay < at.ToTimeSpan() + MorningGrace)
            list.Add(Morning(store, now.Date, memberId));
        if (leaveMinutes is int lead && memberId is not null)
        {
            list.AddRange(Leave(store, now, memberId, lead));
            list.AddRange(Back(store, now, memberId, lead));
        }
        return list;
    }

    /// <summary>Today for this person and the kids: what's on, who's off, and childcare or ride problems.</summary>
    public static Notice Morning(CalendarStore store, DateTime day, string? memberId)
    {
        var members = store.Members.ToDictionary(m => m.Id);
        string Name(string id) => members.TryGetValue(id, out var m) ? m.Name : id;
        bool Relevant(string id) => memberId is null || id == memberId || (members.TryGetValue(id, out var m) && m.Role == Role.Child);

        var planner = Planner.For(store, day, day.AddDays(1));
        var lines = new List<string>();

        foreach (var h in planner.Holidays.Where(h => h.Covers(day) && h.Off.Any(Relevant)))
        {
            var who = string.Join(", ", h.Off.Where(Relevant).Select(Name));
            lines.Add(h.IsPartial ? $"{who} off {TimeText.Range(h.WindowOn(day)!.Value.Start, h.WindowOn(day)!.Value.End)}" : $"{h.Name}: {who} off");
        }

        foreach (var o in planner.Occurrences.Where(o => o.Start < day.AddDays(1) && o.End > day).OrderBy(o => !o.Event.AllDay).ThenBy(o => o.Start))
        {
            var off = planner.OffFor(o);
            var going = o.Event.Members.Where(id => Relevant(id) && !off.Contains(id)).ToList();
            var driving = memberId is not null && (o.Event.DriverOut == memberId || o.Event.DriverBack == memberId) && !o.Event.Members.All(off.Contains);
            if (going.Count == 0 && !driving) continue;
            var who = going.Count == 0 ? "" : " · " + string.Join(", ", going.Select(id => id == memberId ? "you" : Name(id)));
            if (o.Event.AllDay) { lines.Add($"All day: {o.Event.Title}{who}"); continue; }
            var travel = planner.TravelFor(o);
            var leave = travel is { TravelIn: > 0 } ? $" (leave {TimeText.Clock(travel.BusyStart)})" : "";
            lines.Add($"{TimeText.Clock(o.Start)} {o.Event.Title}{who}{leave}{(driving ? " · you drive" : "")}{Count(Remaining(o, ChecklistItem.Out))}");
        }

        var problems = planner.Problems().Where(p => !p.Resolved && p.Kind is "care_gap" or "ride_gap" && p.Start < day.AddDays(1) && p.End > day).ToList();
        lines.AddRange(problems.Take(2).Select(p => "⚠ " + p.Message));
        if (problems.Count > 2) lines.Add($"⚠ {problems.Count - 2} more problem{(problems.Count == 3 ? "" : "s")}");

        if (lines.Count > MaxLines) lines = [.. lines.Take(MaxLines - 1), $"+{lines.Count - (MaxLines - 1)} more"];
        var title = $"Today · {TimeText.Day(day)}";
        return new Notice($"morning:{day:yyyy-MM-dd}", title, string.Join("\n", lines), "morning", TtlSeconds: (int)MorningGrace.TotalSeconds, Silent: lines.Count == 0);
    }

    /// <summary>
    /// "Leave in 15 min": for timed events this person is in (and not off for) or drives, from <paramref name="lead"/>
    /// minutes before leave-by (start minus travel) until then. Events without travel time only remind when their
    /// checklist has something left to do. The count of what's left on the "before leaving home" list goes in the
    /// title, the items in the body. Keyed by the leave time, so a moved event reminds again.
    /// </summary>
    public static IEnumerable<Notice> Leave(CalendarStore store, DateTime now, string memberId, int lead)
    {
        var members = store.Members.ToDictionary(m => m.Id);
        string Name(string id) => members.TryGetValue(id, out var m) ? m.Name : id;
        var planner = Planner.For(store, now.Date, now.Date.AddDays(2));
        foreach (var o in planner.Occurrences.Where(o => !o.Event.AllDay && o.Start > now && o.Start <= now.AddHours(12)))
        {
            var off = planner.OffFor(o);
            var going = o.Event.Members.Contains(memberId) && !off.Contains(memberId);
            var driving = o.Event.DriverOut == memberId && !o.Event.Members.All(off.Contains);
            if (!going && !driving) continue;
            var left = Remaining(o, ChecklistItem.Out);
            var travel = planner.TravelFor(o) is { TravelIn: > 0 } t ? t : null;
            if (travel is null && left.Count == 0) continue;
            var leaveBy = travel?.BusyStart ?? o.Start;
            if (now < leaveBy.AddMinutes(-lead) || now >= leaveBy) continue;
            var minutes = (int)Math.Ceiling((leaveBy - now).TotalMinutes);
            var others = o.Event.Members.Where(id => id != memberId && !off.Contains(id)).Select(Name).ToList();
            var where = o.Event.PlaceId is { } pid ? store.GetPlace(pid)?.Name : o.Event.Address;
            var body = string.Join(" · ", new[]
            {
                $"{o.Event.Title} at {TimeText.Clock(o.Start)}",
                where,
                driving && !going ? $"you drive {string.Join(", ", others)}" : others.Count > 0 ? $"with {string.Join(", ", others)}" : null,
            }.Where(s => !string.IsNullOrWhiteSpace(s))) + ListLine(left);
            var title = travel is not null ? $"Leave in {minutes} min ({TimeText.Clock(leaveBy)})" : $"{o.Event.Title} in {minutes} min";
            yield return new Notice($"leave:{o.OccurrenceId}:{leaveBy:yyyyMMddTHHmm}", title + Count(left), body,
                $"leave-{o.OccurrenceId}", TtlSeconds: Math.Max(60, (int)(leaveBy - now).TotalSeconds), Urgent: true);
        }
    }

    /// <summary>
    /// "Swim ends in 15 min · 2 on the list": the "before leaving the place" checklist, <paramref name="lead"/> minutes
    /// before the end, for people at the event and whoever picks up. Only while something on it is left.
    /// </summary>
    public static IEnumerable<Notice> Back(CalendarStore store, DateTime now, string memberId, int lead)
    {
        var planner = Planner.For(store, now.Date.AddDays(-1), now.Date.AddDays(2));
        foreach (var o in planner.Occurrences.Where(o => !o.Event.AllDay && o.End > now && o.End <= now.AddMinutes(lead)))
        {
            var off = planner.OffFor(o);
            var there = o.Event.Members.Contains(memberId) && !off.Contains(memberId);
            var pickingUp = o.Event.DriverBack == memberId && !o.Event.Members.All(off.Contains);
            if (!there && !pickingUp) continue;
            var left = Remaining(o, ChecklistItem.Back);
            if (left.Count == 0) continue;
            var minutes = (int)Math.Ceiling((o.End - now).TotalMinutes);
            yield return new Notice($"back:{o.OccurrenceId}:{o.End:yyyyMMddTHHmm}", $"{o.Event.Title} ends in {minutes} min{Count(left)}",
                "Before leaving: " + string.Join(", ", left), $"back-{o.OccurrenceId}", TtlSeconds: Math.Max(60, (int)(o.End - now).TotalSeconds), Urgent: true);
        }
    }

    private static List<string> Remaining(Occurrence o, string leg) => o.Checklist(leg).Where(c => !c.Done).Select(c => c.Item.Text).ToList();

    /// <summary>" · 3 on the list", or nothing.</summary>
    private static string Count(List<string> left) => left.Count == 0 ? "" : $" · {left.Count} on the list";

    private static string ListLine(List<string> left) => left.Count == 0 ? "" : "\n☐ " + string.Join(", ", left);
}
