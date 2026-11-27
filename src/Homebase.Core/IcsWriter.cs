using System.Text;

namespace Homebase.Core;

/// <summary>Exports the calendar as iCalendar (RFC 5545), keeping RRULEs and cancelled occurrences.</summary>
public static class IcsWriter
{
    /// <param name="refresh">For a subscription feed: how often Calendar apps should fetch it again.</param>
    public static string Write(CalendarStore store, TimeSpan? refresh = null)
    {
        var members = store.Members.ToDictionary(m => m.Id, m => m.Name);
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
        foreach (var e in store.Events.OrderBy(e => e.Start))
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
            Line(sb, $"SUMMARY:{Escape(e.Title)}");
            var who = string.Join(", ", e.Members.Select(id => members.GetValueOrDefault(id, id)));
            var description = string.IsNullOrWhiteSpace(e.Notes) ? $"For: {who}" : $"For: {who}\n{e.Notes}";
            Line(sb, $"DESCRIPTION:{Escape(description)}");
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
