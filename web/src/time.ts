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

/**
 * Parses what someone typed into a time box: "9", "930", "9:30", "9.30 pm", "9p", "21:30", "noon", "midnight".
 * Without am/pm, hours 1–12 take the period of `prev` ("HH:mm"), defaulting to am. Returns "HH:mm" or null.
 */
export function parseClock(text: string, prev = ''): string | null {
  const t = text.trim().toLowerCase().replace(/\s+/g, '');
  if (t === 'noon') return '12:00';
  if (t === 'midnight') return '00:00';
  const m = /^(\d{1,2})(?:[:.]?(\d{2}))?(a|p|am|pm|a\.m\.|p\.m\.)?$/.exec(t);
  if (!m) return null;
  let h = Number(m[1]);
  const mi = m[2] ? Number(m[2]) : 0;
  if (mi > 59) return null;
  const suffix = m[3]?.[0];
  if (suffix) {
    if (h < 1 || h > 12) return null;
    h = (h % 12) + (suffix === 'p' ? 12 : 0);
  } else if (h > 23) {
    return null;
  } else if (h >= 1 && h <= 12) {
    const pm = Number(prev.slice(0, 2)) >= 12;
    h = (h % 12) + (pm ? 12 : 0);
  }
  return `${pad(h)}:${pad(mi)}`;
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

export const dayNames: { key: string; short: string }[] = [
  { key: 'monday', short: 'Mo' }, { key: 'tuesday', short: 'Tu' }, { key: 'wednesday', short: 'We' },
  { key: 'thursday', short: 'Th' }, { key: 'friday', short: 'Fr' }, { key: 'saturday', short: 'Sa' }, { key: 'sunday', short: 'Su' },
];
