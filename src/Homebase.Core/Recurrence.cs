using System.Globalization;

namespace Homebase.Core;

/// <summary>
/// A practical subset of iCalendar RRULE: FREQ (DAILY, WEEKLY, MONTHLY, YEARLY), INTERVAL, COUNT,
/// UNTIL, BYDAY (with ordinals for monthly/yearly, e.g. 2TU, -1FR), BYMONTHDAY and BYMONTH.
/// The rule string is stored as-is so ICS import/export stays lossless.
/// </summary>
public sealed class RecurrenceRule
{
    public string Freq { get; private init; } = "WEEKLY";
    public int Interval { get; private init; } = 1;
    public int? Count { get; private init; }
    public DateTime? Until { get; private init; }
    public List<(int Ordinal, DayOfWeek Day)> ByDay { get; } = [];
    public List<int> ByMonthDay { get; } = [];
    public List<int> ByMonth { get; } = [];

    private static readonly Dictionary<string, DayOfWeek> Days = new()
    {
        ["MO"] = DayOfWeek.Monday, ["TU"] = DayOfWeek.Tuesday, ["WE"] = DayOfWeek.Wednesday,
        ["TH"] = DayOfWeek.Thursday, ["FR"] = DayOfWeek.Friday, ["SA"] = DayOfWeek.Saturday, ["SU"] = DayOfWeek.Sunday,
    };

    public static RecurrenceRule Parse(string rule)
    {
        var text = rule.Trim();
        if (text.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase)) text = text[6..];
        string? freq = null;
        int interval = 1;
        int? count = null;
        DateTime? until = null;
        var r = new List<(string, string)>();
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq < 0) throw new StoreException($"Bad recurrence part '{part}'.");
            r.Add((part[..eq].Trim().ToUpperInvariant(), part[(eq + 1)..].Trim().ToUpperInvariant()));
        }

        var result = new RecurrenceRule();
        foreach (var (key, value) in r)
        {
            switch (key)
            {
                case "FREQ":
                    if (value is not ("DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY")) throw new StoreException($"Unsupported FREQ '{value}'.");
                    freq = value;
                    break;
                case "INTERVAL":
                    interval = int.TryParse(value, out var i) && i > 0 ? i : throw new StoreException("INTERVAL must be a positive number.");
                    break;
                case "COUNT":
                    count = int.TryParse(value, out var c) && c > 0 ? c : throw new StoreException("COUNT must be a positive number.");
                    break;
                case "UNTIL":
                    until = ParseUntil(value);
                    break;
                case "BYDAY":
                    foreach (var d in value.Split(','))
                    {
                        var code = d[^2..];
                        if (!Days.TryGetValue(code, out var day)) throw new StoreException($"Bad BYDAY '{d}'.");
                        var ord = d.Length > 2 ? int.Parse(d[..^2], CultureInfo.InvariantCulture) : 0;
                        result.ByDay.Add((ord, day));
                    }
                    break;
                case "BYMONTHDAY":
                    result.ByMonthDay.AddRange(value.Split(',').Select(v => int.Parse(v, CultureInfo.InvariantCulture)));
                    break;
                case "BYMONTH":
                    result.ByMonth.AddRange(value.Split(',').Select(v => int.Parse(v, CultureInfo.InvariantCulture)));
                    break;
                case "WKST":
                    break; // weeks always start Monday
                default:
                    throw new StoreException($"Unsupported recurrence part '{key}'.");
            }
        }
        if (freq is null) throw new StoreException("Recurrence needs FREQ.");
        var parsed = new RecurrenceRule { Freq = freq, Interval = interval, Count = count, Until = until };
        parsed.ByDay.AddRange(result.ByDay);
        parsed.ByMonthDay.AddRange(result.ByMonthDay);
        parsed.ByMonth.AddRange(result.ByMonth);
        return parsed;
    }

    private static DateTime ParseUntil(string value)
    {
        string[] formats = ["yyyyMMdd'T'HHmmss'Z'", "yyyyMMdd'T'HHmmss", "yyyyMMdd"];
        if (!DateTime.TryParseExact(value, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw new StoreException($"Bad UNTIL '{value}'.");
        // A date-only UNTIL includes that whole day.
        return value.Length == 8 ? d.AddDays(1).AddTicks(-1) : d;
    }

    /// <summary>Occurrence start times from <paramref name="dtStart"/>, in order, up to <paramref name="limit"/>.</summary>
    public IEnumerable<DateTime> Starts(DateTime dtStart, DateTime limit)
    {
        var produced = 0;
        var time = dtStart.TimeOfDay;
        var startDate = dtStart.Date;
        var hardStop = startDate.AddYears(60);
        for (var day = startDate; day <= limit.Date && day < hardStop; day = day.AddDays(1))
        {
            if (!Matches(day, startDate)) continue;
            var start = day + time;
            if (Until is not null && start > Until) yield break;
            produced++;
            yield return start;
            if (Count is not null && produced >= Count) yield break;
        }
    }

    private bool Matches(DateTime day, DateTime startDate)
    {
        switch (Freq)
        {
            case "DAILY":
                if ((day - startDate).Days % Interval != 0) return false;
                if (ByMonth.Count > 0 && !ByMonth.Contains(day.Month)) return false;
                return ByDay.Count == 0 || ByDay.Any(b => b.Day == day.DayOfWeek);
            case "WEEKLY":
                {
                    var weeks = (WeekStart(day) - WeekStart(startDate)).Days / 7;
                    if (weeks % Interval != 0) return false;
                    if (ByMonth.Count > 0 && !ByMonth.Contains(day.Month)) return false;
                    return ByDay.Count == 0 ? day.DayOfWeek == startDate.DayOfWeek : ByDay.Any(b => b.Day == day.DayOfWeek);
                }
            case "MONTHLY":
                {
                    var months = (day.Year - startDate.Year) * 12 + day.Month - startDate.Month;
                    if (months % Interval != 0) return false;
                    if (ByMonth.Count > 0 && !ByMonth.Contains(day.Month)) return false;
                    return MatchesWithinMonth(day, startDate);
                }
            case "YEARLY":
                {
                    if ((day.Year - startDate.Year) % Interval != 0) return false;
                    var months = ByMonth.Count > 0 ? ByMonth : [startDate.Month];
                    if (!months.Contains(day.Month)) return false;
                    return MatchesWithinMonth(day, startDate);
                }
        }
        return false;
    }

    private bool MatchesWithinMonth(DateTime day, DateTime startDate)
    {
        var dim = DateTime.DaysInMonth(day.Year, day.Month);
        if (ByMonthDay.Count > 0)
            return ByMonthDay.Any(md => md > 0 ? day.Day == md : day.Day == dim + md + 1);
        if (ByDay.Count > 0)
        {
            foreach (var (ord, dow) in ByDay)
            {
                if (day.DayOfWeek != dow) continue;
                if (ord == 0) return true;
                var nth = (day.Day - 1) / 7 + 1;
                var nthFromEnd = -((dim - day.Day) / 7 + 1);
                if (ord == nth || ord == nthFromEnd) return true;
            }
            return false;
        }
        return day.Day == startDate.Day;
    }

    private static DateTime WeekStart(DateTime d) => d.AddDays(-(((int)d.DayOfWeek + 6) % 7));

    /// <summary>Occurrences of an event overlapping [from, to).</summary>
    public static IEnumerable<Occurrence> Expand(CalendarEvent e, DateTime from, DateTime to)
    {
        if (e.Recurrence is null)
        {
            if (e.Start < to && e.End > from) yield return new Occurrence(e.Id, e, e.Start, e.End);
            yield break;
        }
        var rule = Parse(e.Recurrence);
        var duration = e.Duration;
        var exdates = e.ExDates.ToHashSet();
        foreach (var start in rule.Starts(e.Start, to))
        {
            if (start >= to) yield break;
            var end = start + duration;
            if (end <= from || exdates.Contains(start)) continue;
            yield return new Occurrence(Occurrence.MakeId(e, start), e, start, end);
        }
    }

    /// <summary>A copy of the rule that stops before <paramref name="before"/> (for "this and following" splits).</summary>
    public static string WithUntil(string rule, DateTime before)
    {
        var parts = rule.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !p.StartsWith("UNTIL=", StringComparison.OrdinalIgnoreCase) && !p.StartsWith("COUNT=", StringComparison.OrdinalIgnoreCase))
            .ToList();
        parts.Add($"UNTIL={before.AddMinutes(-1):yyyyMMdd'T'HHmmss}");
        return string.Join(';', parts);
    }

    public static string WithoutCount(string rule) => string.Join(';', rule.Split(';', StringSplitOptions.RemoveEmptyEntries)
        .Where(p => !p.StartsWith("COUNT=", StringComparison.OrdinalIgnoreCase)));
}
