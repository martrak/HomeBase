// Household wall-clock helpers. Strings look like "2026-11-16T08:30:00"; Date objects are used only as
// containers for the same wall-clock fields, never converted between zones.

export const pad = (n: number) => String(n).padStart(2, '0');

export function parse(s: string): Date {
  const [d, t = '00:00:00'] = s.split('T');
  const [y, m, day] = d.split('-').map(Number);
  const [h, mi, sec] = t.split(':').map(Number);
  return new Date(y, m - 1, day, h || 0, mi || 0, Math.floor(sec || 0));
}

export const dateKey = (d: Date) => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
/** 24-hour "HH:mm" — for stored/form values, never shown to the user. */
export const hhmm = (d: Date) => `${pad(d.getHours())}:${pad(d.getMinutes())}`;
export const stamp = (d: Date) => `${dateKey(d)}T${hhmm(d)}:00`;

/** 12-hour display time: "9am", "9:30pm", "12pm". */
export function timeStr(d: Date, withPeriod = true): string {
  const h = d.getHours();
  const m = d.getMinutes();
  const h12 = h % 12 === 0 ? 12 : h % 12;
  return `${h12}${m ? `:${pad(m)}` : ''}${withPeriod ? (h < 12 ? 'am' : 'pm') : ''}`;
}

/** Display form of an "HH:mm" value. */
export const clockLabel = (v: string) => (v ? timeStr(parse(`2000-01-01T${v}`)) : '');

/** A length of time: "1h 30m" (short, beside the length chips) or "1 hr 30 min" (long, in the time list). */
export function durationLabel(mins: number, style: 'short' | 'long' = 'short'): string {
  const h = Math.floor(mins / 60);
  const m = Math.round(mins % 60);
  if (style === 'long') return !h ? `${m} min` : m ? `${h} hr ${m} min` : `${h} hr${h === 1 ? '' : 's'}`;
  return h && m ? `${h}h ${m}m` : h ? `${h}h` : `${m}m`;
}

export const toMinutes = (v: string) => Number(v.slice(0, 2)) * 60 + Number(v.slice(3, 5));
export const fromMinutes = (m: number) => `${pad(Math.floor(((m % 1440) + 1440) % 1440 / 60))}:${pad(((m % 60) + 60) % 60)}`;

/**
 * Turns partly-typed time text into ranked "HH:mm" suggestions, so the picker can show what each keystroke
 * means instead of guessing silently. Accepts "9", "93", "930", "9:30", "9.30p", "9 pm", "21", "2130", "noon",
 * "midnight". Readings where the typed digits cover the whole hour rank first; then, with `from` (an end time),
 * the shortest length after `from`; otherwise daytime (6am–10pm) readings first, earliest first.
 */
export function suggestTimes(text: string, { from, step = 15, limit = 8 }: { from?: string; step?: number; limit?: number } = {}): string[] {
  const t = text.trim().toLowerCase().replace(/[\s.]/g, '').replace(/m$/, '');
  if (!t) return [];
  if ('noon'.startsWith(t) && t.startsWith('n')) return ['12:00'];
  if ('midnight'.startsWith(t) && t.startsWith('mi')) return ['00:00'];
  const m = /^(\d{1,4}|\d{1,2}:\d{0,2})([ap])?$/.exec(t);
  if (!m) return [];
  const digits = m[1].replace(':', '');
  const colon = m[1].includes(':') ? m[1].indexOf(':') : -1;
  const suffix = m[2];

  const candidates = new Set<number>();
  for (let x = 0; x < 1440; x += step) candidates.add(x);
  // Exact minutes typed off the step grid ("9:07", "1205").
  const exact = colon >= 0 ? [m[1].slice(0, colon), m[1].slice(colon + 1)] : digits.length >= 3 ? [digits.slice(0, digits.length - 2), digits.slice(-2)] : null;
  if (exact && exact[1].length === 2) {
    const h = Number(exact[0]); const mi = Number(exact[1]);
    if (mi < 60 && h < 24) { candidates.add(h * 60 + mi); if (h >= 1 && h <= 12) candidates.add(((h % 12) + 12) * 60 + mi); if (h === 12) candidates.add(mi); }
  }

  const scored: { v: number; score: number }[] = [];
  for (const v of candidates) {
    const h24 = Math.floor(v / 60); const mi = v % 60;
    const h12 = h24 % 12 || 12; const period = h24 < 12 ? 'a' : 'p';
    if (suffix && suffix !== period) continue;
    // Each way of writing this time, with the length of its hour part.
    const forms: [string, number][] = [[`${h12}${pad(mi)}`, String(h12).length]];
    if (!suffix) forms.push([`${pad(h24)}${pad(mi)}`, 2], [`${h24}${pad(mi)}`, String(h24).length]);
    if (colon >= 0) {
      // With a colon the hour is whatever came before it.
      const hourTyped = Number(m[1].slice(0, colon)); const minTyped = m[1].slice(colon + 1);
      const okHour = hourTyped === h12 || (!suffix && hourTyped === h24);
      if (!okHour || !pad(mi).startsWith(minTyped)) continue;
      scored.push({ v, score: rank(v, 0) });
      continue;
    }
    let best = Infinity;
    for (const [f, hourLen] of forms) {
      if (!f.startsWith(digits)) continue;
      // Tier 0: whole hour typed, preferring the reading whose hour uses more of the digits ("13" → 1pm, not 1:3x).
      const tier = digits.length >= hourLen ? (hourLen === Math.min(2, digits.length) ? 0 : 1) : 2;
      best = Math.min(best, tier);
    }
    if (best !== Infinity) scored.push({ v, score: rank(v, best) });
  }
  function rank(v: number, tier: number): number {
    const context = from
      ? ((v - toMinutes(from) + 1440) % 1440 || 1440)
      : (v >= 360 && v < 1320 ? 0 : 2000) + ((v - 360 + 1440) % 1440);
    return tier * 10000 + context;
  }
  return scored.sort((a, b) => a.score - b.score).slice(0, limit).map((x) => fromMinutes(x.v));
}

export function addDays(d: Date, n: number): Date {
  const r = new Date(d);
  r.setDate(r.getDate() + n);
  return r;
}

export const startOfDay = (d: Date) => new Date(d.getFullYear(), d.getMonth(), d.getDate());

export function addMinutes(d: Date, n: number): Date {
  return new Date(d.getTime() + n * 60000);
}

const days = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'];
const longDays = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];
const months = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
const longMonths = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'];

export const dayLabel = (d: Date) => `${days[d.getDay()]} ${d.getDate()} ${months[d.getMonth()]}`;
export const longDayLabel = (d: Date) => `${longDays[d.getDay()]} ${d.getDate()} ${longMonths[d.getMonth()]}`;
export const monthLabel = (d: Date) => `${longMonths[d.getMonth()]} ${d.getFullYear()}`;
export const shortDate = (s: string) => dayLabel(parse(s));

export function range(start: string, end: string, allDay = false): string {
  const s = parse(start);
  const e = parse(end);
  if (allDay) {
    const last = addDays(e, -1);
    return dateKey(s) === dateKey(last) ? 'All day' : `${dayLabel(s)} – ${dayLabel(last)}`;
  }
  const samePeriod = (s.getHours() < 12) === (e.getHours() < 12) && dateKey(s) === dateKey(e);
  return dateKey(s) === dateKey(e) || (e.getHours() === 0 && e.getMinutes() === 0 && dateKey(addDays(s, 1)) === dateKey(e))
    ? `${timeStr(s, !samePeriod)}–${timeStr(e)}`
    : `${dayLabel(s)} ${timeStr(s)} – ${dayLabel(e)} ${timeStr(e)}`;
}

export function isoWeek(d: Date): number {
  const t = new Date(Date.UTC(d.getFullYear(), d.getMonth(), d.getDate()));
  const day = t.getUTCDay() || 7;
  t.setUTCDate(t.getUTCDate() + 4 - day);
  const yearStart = new Date(Date.UTC(t.getUTCFullYear(), 0, 1));
  return Math.ceil(((t.getTime() - yearStart.getTime()) / 86400000 + 1) / 7);
}

export function overlapsDay(start: string, end: string, day: Date): boolean {
  const s = parse(start).getTime();
  const e = parse(end).getTime();
  const ds = startOfDay(day).getTime();
  const de = addDays(startOfDay(day), 1).getTime();
  return s < de && e > ds;
}

export function relativeDays(n: number): string {
  if (n === 0) return 'today';
  if (n === 1) return 'tomorrow';
  if (n < 0) return `${-n} days ago`;
  return `in ${n} days`;
}

/** Weekdays from Monday: `short` for day pickers ("Mo"), `abbr` in text ("Mon"). */
export const dayNames: { key: string; short: string; abbr: string }[] = [
  { key: 'monday', short: 'Mo', abbr: 'Mon' }, { key: 'tuesday', short: 'Tu', abbr: 'Tue' }, { key: 'wednesday', short: 'We', abbr: 'Wed' },
  { key: 'thursday', short: 'Th', abbr: 'Thu' }, { key: 'friday', short: 'Fr', abbr: 'Fri' }, { key: 'saturday', short: 'Sa', abbr: 'Sat' },
  { key: 'sunday', short: 'Su', abbr: 'Sun' },
];
