using System.Text;

namespace Homebase.Core;

/// <summary>Exports the calendar as iCalendar (RFC 5545), keeping RRULEs and cancelled occurrences.</summary>
public static class IcsWriter
{
    /// <param name="refresh">For a subscription feed: how often Calendar apps should fetch it again.</param>
    /// <param name="whoInTitle">
    /// For a subscription feed: who's in each event goes in its title too ("Dentist (Mia)"), since a phone's Calendar
    /// widget shows only titles. "Everyone" when it's the whole family (adults and children).
    /// </param>
    /// <param name="feedOnly">
    /// For a subscription feed: only the events that go on it (<see cref="CalendarEvent.InFeed"/>). Repeating supervised
    /// events are left out unless set, since they're routine and would crowd a phone's Calendar widget.
    /// </param>
    /// <param name="appUrl">
    /// For a subscription feed: the app's address, so each event links back to itself there (<c>/#event=id</c>), to
    /// edit it from the phone's read-only calendar.
    /// </param>
    public static string Write(CalendarStore store, TimeSpan? refresh = null, bool whoInTitle = false, bool feedOnly = false, string? appUrl = null)
    {
        var members = store.Members.ToDictionary(m => m.Id, m => m.Name);
        var family = store.Members.Where(m => m.Role is Role.Adult or Role.Child).Select(m => m.Id).ToHashSet();
        var places = store.Places.ToDictionary(p => p.Id);
        var sb = new StringBuilder();
        Line(sb, "BEGIN:VCALENDAR");
        Line(sb, "VERSION:2.0");
        Line(sb, "PRODID:-//Homebase//Family calendar//EN");
        Line(sb, "CALSCALE:GREGORIAN");
        Line(sb, $"X-WR-CALNAME:{Escape(store.Settings.HouseholdName)}");
        if (refresh is { } every)
        {
            Line(sb, $"REFRESH-INTERVAL;VALUE=DURATION:PT{(int)every.TotalMinutes}M");
            Line(sb, $"X-PUBLISHED-TTL:PT{(int)every.TotalMinutes}M");
        }
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'");
        var events = store.Events;
        if (feedOnly)
        {
            var byId = events.ToDictionary(e => e.Id);
            events = events.Where(e => InFeed(e, byId)).ToList();
        }
        foreach (var e in events.OrderBy(e => e.Start))
        {
            Line(sb, "BEGIN:VEVENT");
            Line(sb, $"UID:{e.Id}@homebase");
            Line(sb, $"DTSTAMP:{stamp}");
            if (e.AllDay)
            {
                Line(sb, $"DTSTART;VALUE=DATE:{e.Start:yyyyMMdd}");
                Line(sb, $"DTEND;VALUE=DATE:{e.End:yyyyMMdd}");
                if (e.Busy is bool busy) Line(sb, busy ? "TRANSP:OPAQUE" : "TRANSP:TRANSPARENT");
            }
            else
            {
                Line(sb, $"DTSTART:{e.Start:yyyyMMdd'T'HHmmss}");
                Line(sb, $"DTEND:{e.End:yyyyMMdd'T'HHmmss}");
            }
            if (e.ParentId is not null && e.OriginalStart is DateTime orig)
                Line(sb, $"RECURRENCE-ID:{orig:yyyyMMdd'T'HHmmss}");
            var who = string.Join(", ", e.Members.Select(id => members.GetValueOrDefault(id, id)));
            Line(sb, $"SUMMARY:{Escape(whoInTitle ? TitleWithWho(e, members, family) : e.Title)}");
            var description = string.IsNullOrWhiteSpace(e.Notes) ? $"For: {who}" : $"For: {who}\n{e.Notes}";
            var link = appUrl is null ? null : EventLink(appUrl, e.Id);
            if (link is not null) description += $"\n\nEdit in Homebase: {link}";
            Line(sb, $"DESCRIPTION:{Escape(description)}");
            if (link is not null) Line(sb, $"URL;VALUE=URI:{link}");
            var location = e.PlaceId is not null && places.TryGetValue(e.PlaceId, out var p) ? (p.Address ?? p.Name) : e.Address;
            if (!string.IsNullOrWhiteSpace(location)) Line(sb, $"LOCATION:{Escape(location)}");
            if (e.Category is not null) Line(sb, $"CATEGORIES:{Escape(e.Category.ToUpperInvariant())}");
            if (e.Recurrence is not null) Line(sb, $"RRULE:{e.Recurrence}");
            foreach (var ex in e.ExDates)
                Line(sb, e.AllDay ? $"EXDATE;VALUE=DATE:{ex:yyyyMMdd}" : $"EXDATE:{ex:yyyyMMdd'T'HHmmss}");
            foreach (var r in e.RemindMinutes)
            {
                Line(sb, "BEGIN:VALARM");
                Line(sb, "ACTION:DISPLAY");
                Line(sb, $"DESCRIPTION:{Escape(e.Title)}");
                // Negative: an all-day event's reminder during the day itself, after its midnight start.
                Line(sb, r >= 0 ? $"TRIGGER:-PT{r}M" : $"TRIGGER:PT{-r}M");
                Line(sb, "END:VALARM");
            }
            Line(sb, "END:VEVENT");
        }
        Line(sb, "END:VCALENDAR");
        return sb.ToString();
    }

    /// <summary>The app opened on an event's edit sheet (see App.tsx).</summary>
    public static string EventLink(string appUrl, string eventId) => $"{appUrl.TrimEnd('/')}/#event={Uri.EscapeDataString(eventId)}";

    /// <summary>How far ahead the problems feed looks.</summary>
    public static readonly TimeSpan ProblemsAhead = TimeSpan.FromDays(42);

    /// <summary>
    /// A calendar of the open childcare and ride gaps from now on (<see cref="ProblemsAhead"/>), one event per gap, for a
    /// separate subscription the phone shows in its own colour. A gap leaves it once it's covered or marked fine.
    /// </summary>
    public static string WriteProblems(CalendarStore store, DateTime now, TimeSpan? refresh = null)
    {
        var problems = OpenGaps(store, now);
        var sb = new StringBuilder();
        Line(sb, "BEGIN:VCALENDAR");
        Line(sb, "VERSION:2.0");
        Line(sb, "PRODID:-//Homebase//Childcare gaps//EN");
        Line(sb, "CALSCALE:GREGORIAN");
        Line(sb, $"X-WR-CALNAME:{Escape($"{store.Settings.HouseholdName} · Childcare gaps")}");
        Line(sb, "X-APPLE-CALENDAR-COLOR:#E03131");
        if (refresh is { } every)
        {
            Line(sb, $"REFRESH-INTERVAL;VALUE=DURATION:PT{(int)every.TotalMinutes}M");
            Line(sb, $"X-PUBLISHED-TTL:PT{(int)every.TotalMinutes}M");
        }
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'");
        foreach (var p in problems)
        {
            var title = "⚠ " + GapTitle(p, store);
            var uid = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(p.Key)))[..32];
            Line(sb, "BEGIN:VEVENT");
            Line(sb, $"UID:gap-{uid}@homebase");
            Line(sb, $"DTSTAMP:{stamp}");
            Line(sb, $"DTSTART:{p.Start:yyyyMMdd'T'HHmmss}");
            Line(sb, $"DTEND:{(p.End > p.Start ? p.End : p.Start.AddMinutes(15)):yyyyMMdd'T'HHmmss}");
            Line(sb, $"SUMMARY:{Escape(title)}");
            Line(sb, $"DESCRIPTION:{Escape(p.Message + "\nOpen Homebase to plan cover or mark it fine.")}");
            Line(sb, "TRANSP:TRANSPARENT");
            Line(sb, "END:VEVENT");
        }
        Line(sb, "END:VCALENDAR");
        return sb.ToString();
    }

    /// <summary>The open childcare and ride gaps from now to <see cref="ProblemsAhead"/>, soonest first.</summary>
    public static List<Problem> OpenGaps(CalendarStore store, DateTime now) =>
        Planner.For(store, now.Date, now.Date + ProblemsAhead).Problems()
            .Where(p => !p.Resolved && p.Kind is "care_gap" or "ride_gap" && p.End > now)
            .OrderBy(p => p.Start).ToList();

    /// <summary>"Care gap: Mia, Leo", "No pick-up: Mia".</summary>
    public static string GapTitle(Problem p, CalendarStore store)
    {
        var names = store.Members.ToDictionary(m => m.Id, m => m.Name);
        var who = string.Join(", ", (p.Children.Count > 0 ? p.Children : p.Members).Select(id => names.GetValueOrDefault(id, id)));
        return p.Kind == "care_gap" ? $"Care gap: {who}" : $"No {(p.Leg == "back" ? "pick-up" : "drop-off")}: {who}";
    }

    /// <summary>The open gaps for a home-screen widget (see web/public/widgets/care-gaps.js): what, when, and how far it looked.</summary>
    public static GapsReport Gaps(CalendarStore store, DateTime now) => new(
        store.Settings.HouseholdName, now, now.Date + ProblemsAhead,
        OpenGaps(store, now).Select(p => new GapItem(p.Kind, p.Leg, p.Start, p.End > p.Start ? p.End : p.Start.AddMinutes(15), GapTitle(p, store), p.Message)).ToList());

    /// <summary>Set, or else the series' setting for an edited occurrence, or else all but repeating supervised events.</summary>
    public static bool InFeed(CalendarEvent e, IReadOnlyDictionary<string, CalendarEvent> byId) =>
        e.InFeed ?? (e.ParentId is { } parent && byId.TryGetValue(parent, out var series)
            ? InFeed(series, byId)
            : !(e.Supervised && e.Recurrence is not null));

    /// <summary>
    /// "Dentist (Mia)", "Soccer (Leo, Steve)", "Squad party (Everyone)", "Zoo (Everyone, Grandma)": "Everyone" stands for
    /// the whole family (adults and children), with anyone else after it. Just the title when nobody's in it.
    /// </summary>
    private static string TitleWithWho(CalendarEvent e, Dictionary<string, string> members, HashSet<string> family)
    {
        var ids = e.Members.Distinct().ToList();
        if (ids.Count == 0) return e.Title;
        var everyone = family.Count > 2 && family.All(ids.Contains);
        var names = (everyone ? ["Everyone"] : Enumerable.Empty<string>())
            .Concat(ids.Where(id => !everyone || !family.Contains(id)).Select(id => members.GetValueOrDefault(id, id)));
        return $"{e.Title} ({string.Join(", ", names)})";
    }

    private static string Escape(string s) =>
        s.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\r", "").Replace("\n", "\\n");

    /// <summary>Writes a content line, folded at 75 octets.</summary>
    private static void Line(StringBuilder sb, string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line);
        if (bytes.Length <= 75) { sb.Append(line).Append("\r\n"); return; }
        var current = new StringBuilder();
        var size = 0;
        var first = true;
        foreach (var rune in line.EnumerateRunes())
        {
            var len = rune.Utf8SequenceLength;
            if (size + len > (first ? 75 : 74))
            {
                sb.Append(first ? "" : " ").Append(current).Append("\r\n");
                current.Clear();
                size = 0;
                first = false;
            }
            current.Append(rune.ToString());
            size += len;
        }
        sb.Append(first ? "" : " ").Append(current).Append("\r\n");
    }
}

public sealed record GapItem(string Kind, string? Leg, DateTime Start, DateTime End, string Title, string Message);

/// <summary>The open gaps up to <see cref="Through"/>; none means all covered until then.</summary>
public sealed record GapsReport(string Household, DateTime Generated, DateTime Through, List<GapItem> Gaps);
