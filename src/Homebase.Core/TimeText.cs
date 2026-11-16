using System.Globalization;

namespace Homebase.Core;

/// <summary>
/// Times as people read them, matching the web calendar (time.ts): "3pm", "8:30am", "3:15–5pm".
/// For messages and summaries only; stored and tool values stay ISO / 24-hour.
/// </summary>
public static class TimeText
{
    /// <summary>"8am", "3:15pm"; without the period when <paramref name="period"/> is false.</summary>
    public static string Clock(DateTime t, bool period = true)
    {
        var h12 = t.Hour % 12 == 0 ? 12 : t.Hour % 12;
        var text = t.Minute == 0 ? h12.ToString(CultureInfo.InvariantCulture) : $"{h12}:{t.Minute:00}";
        return period ? text + (t.Hour < 12 ? "am" : "pm") : text;
    }

    /// <summary>"3:15–5pm", "11am–1pm"; the day is added to the end when it isn't the start's day (or the midnight after it).</summary>
    public static string Range(DateTime start, DateTime end)
    {
        var endsMidnightAfter = end.TimeOfDay == TimeSpan.Zero && end.Date == start.Date.AddDays(1);
        if (start.Date != end.Date && !endsMidnightAfter) return $"{Clock(start)} – {Day(end)} {Clock(end)}";
        var samePeriod = start.Date == end.Date && start.Hour < 12 == end.Hour < 12;
        return $"{Clock(start, !samePeriod)}–{Clock(end)}";
    }

    /// <summary>"Mon 16 Nov".</summary>
    public static string Day(DateTime t) => t.ToString("ddd d MMM", CultureInfo.InvariantCulture);

    /// <summary>"Mon 16 Nov 3:15–5pm".</summary>
    public static string DayRange(DateTime start, DateTime end) => $"{Day(start)} {Range(start, end)}";
}
