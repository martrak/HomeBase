/**
 * iCalendar repeat rules (RRULE values, without the "RRULE:" prefix) in plain words: "Every weekday until
 * Jun 25, 2027", "Every 2 weeks on Tue and Thu", "Monthly on the last Friday". Rules using parts this doesn't
 * know (BYSETPOS, BYHOUR, ...) come back as the rule itself rather than a wrong description.
 */

const DAYS: Record<string, [string, string]> = {
  MO: ['Mon', 'Monday'], TU: ['Tue', 'Tuesday'], WE: ['Wed', 'Wednesday'], TH: ['Thu', 'Thursday'],
  FR: ['Fri', 'Friday'], SA: ['Sat', 'Saturday'], SU: ['Sun', 'Sunday'],
};
const WEEKDAYS = ['MO', 'TU', 'WE', 'TH', 'FR'];
const MONTHS = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'];
const KNOWN = new Set(['FREQ', 'INTERVAL', 'BYDAY', 'BYMONTHDAY', 'BYMONTH', 'UNTIL', 'COUNT', 'WKST']);

const ordinal = (n: number) => {
  if (n === -1) return 'last';
  if (n === -2) return 'second to last';
  const s = ['th', 'st', 'nd', 'rd'];
  const v = n % 100;
  return `${n}${s[(v - 20) % 10] ?? s[v] ?? s[0]}`;
};

/** "Mon, Wed and Fri". */
const list = (xs: string[]) => (xs.length <= 1 ? xs.join('') : `${xs.slice(0, -1).join(', ')} and ${xs[xs.length - 1]}`);

/** UNTIL is a date (20270625) or a UTC date-time (20270625T235959Z); either way the day is what matters. */
function untilText(v: string): string | null {
  const m = /^(\d{4})(\d{2})(\d{2})/.exec(v);
  if (!m) return null;
  const d = new Date(Number(m[1]), Number(m[2]) - 1, Number(m[3]));
  return d.toLocaleDateString(undefined, { month: 'short', day: 'numeric', year: 'numeric' });
}

export function describeRule(rule: string | null | undefined): string {
  if (!rule) return '';
  const parts = new Map<string, string>();
  for (const piece of rule.replace(/^RRULE:/i, '').split(';')) {
    const [k, v] = piece.split('=');
    if (k && v) parts.set(k.trim().toUpperCase(), v.trim().toUpperCase());
  }
  const freq = parts.get('FREQ');
  if (!freq || [...parts.keys()].some((k) => !KNOWN.has(k))) return rule;
  const n = Math.max(1, Number(parts.get('INTERVAL') ?? 1) || 1);

  // BYDAY: plain days (MO,WE) or, for monthly and yearly, numbered ones (2TU, -1FR).
  const byDay = (parts.get('BYDAY') ?? '').split(',').filter(Boolean).map((d) => {
    const m = /^([+-]?\d+)?([A-Z]{2})$/.exec(d);
    return m && DAYS[m[2]] ? { nth: m[1] ? Number(m[1]) : null, day: m[2] } : null;
  });
  if (byDay.some((d) => d === null)) return rule;
  const days = byDay as { nth: number | null; day: string }[];
  const plainDays = days.filter((d) => d.nth === null).map((d) => d.day);
  const isWeekdays = plainDays.length === 5 && WEEKDAYS.every((d) => plainDays.includes(d));
  const monthDays = (parts.get('BYMONTHDAY') ?? '').split(',').filter(Boolean).map(Number);
  const months = (parts.get('BYMONTH') ?? '').split(',').filter(Boolean).map((m) => MONTHS[Number(m) - 1]).filter(Boolean);

  let text: string;
  switch (freq) {
    case 'DAILY':
      text = n === 1 ? 'Every day' : `Every ${n} days`;
      if (plainDays.length) text = isWeekdays && n === 1 ? 'Every weekday' : `${text} on ${list(plainDays.map((d) => DAYS[d][0]))}`;
      break;
    case 'WEEKLY':
      if (isWeekdays && n === 1) { text = 'Every weekday'; break; }
      text = n === 1 ? 'Every week' : n === 2 ? 'Every other week' : `Every ${n} weeks`;
      if (plainDays.length === 1 && n === 1) text = `Every ${DAYS[plainDays[0]][1]}`;
      else if (plainDays.length) text += ` on ${list(plainDays.map((d) => DAYS[d][0]))}`;
      break;
    case 'MONTHLY':
      text = n === 1 ? 'Monthly' : `Every ${n} months`;
      if (days.some((d) => d.nth !== null)) text += ` on the ${list(days.map((d) => `${d.nth !== null ? `${ordinal(d.nth)} ` : ''}${DAYS[d.day][1]}`))}`;
      else if (monthDays.length) text += ` on the ${list(monthDays.map(ordinal))}`;
      else if (plainDays.length) text += ` on ${list(plainDays.map((d) => DAYS[d][0]))}`;
      break;
    case 'YEARLY':
      text = n === 1 ? 'Every year' : `Every ${n} years`;
      if (months.length && monthDays.length) text += ` on ${list(months)} ${list(monthDays.map(String))}`;
      else if (months.length && days.some((d) => d.nth !== null)) text += ` on the ${list(days.map((d) => `${d.nth !== null ? `${ordinal(d.nth)} ` : ''}${DAYS[d.day][1]}`))} of ${list(months)}`;
      else if (months.length) text += ` in ${list(months)}`;
      break;
    default:
      return rule;
  }

  const until = parts.get('UNTIL');
  const count = Number(parts.get('COUNT'));
  if (until) {
    const u = untilText(until);
    if (!u) return rule;
    text += ` until ${u}`;
  } else if (count > 0) text += `, ${count} time${count === 1 ? '' : 's'}`;
  return text;
}
