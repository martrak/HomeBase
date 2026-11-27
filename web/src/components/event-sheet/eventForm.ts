import type { CalendarEvent, ChecklistItem, Kind, TransportMode } from '../../api';
import { addDays, dateKey, hhmm, parse, stamp } from '../../time';

/** The event sheet's fields, as the inputs hold them. */
export interface Form {
  title: string; members: string[]; allDay: boolean;
  /** All-day only: out all day (true) or a marker (false); null until chosen. */
  busy: boolean | null;
  date: string; startTime: string; endDate: string; endTime: string;
  repeat: string; customRule: string; until: string; location: string; address: string; kind: Kind; supervised: boolean;
  kidsAlong: boolean; transport: TransportMode | ''; transportNote: string; driverOut: string; driverBack: string;
  category: string; important: boolean; notes: string; travelIn: string; travelOut: string;
  checklist: ChecklistItem[];
  /** Reminders, minutes before the start. */
  remindMinutes: number[];
  /** The assistant's open question about the event; empty once answered. */
  followUp: string;
  /** On the subscription feed; null follows the default (see {@link defaultInFeed}). */
  inFeed: boolean | null;
}

/** Without a setting, everything goes on the subscription feed except repeating supervised events. */
export const defaultInFeed = (f: Form) => !(f.supervised && f.repeat !== 'none');

export type SetField = <K extends keyof Form>(k: K, v: Form[K]) => void;
export type UpdateForm = (fn: (f: Form) => Form) => void;

/** For a repeating event: which occurrences a change applies to. */
export type Scope = 'occurrence' | 'following' | 'series';

export const scopeLabel: Record<Scope, string> = { occurrence: 'this day', following: 'this and following', series: 'the whole series' };

/** `location` value for a typed address rather than a saved place. */
export const ADDRESS = '__address';

export const presets: { key: string; label: string; rule: string }[] = [
  { key: 'none', label: 'Does not repeat', rule: '' },
  { key: 'daily', label: 'Every day', rule: 'FREQ=DAILY' },
  { key: 'weekdays', label: 'Every weekday (Mon–Fri)', rule: 'FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR' },
  { key: 'weekly', label: 'Every week', rule: 'FREQ=WEEKLY' },
  { key: 'biweekly', label: 'Every 2 weeks', rule: 'FREQ=WEEKLY;INTERVAL=2' },
  { key: 'monthly', label: 'Every month', rule: 'FREQ=MONTHLY' },
  { key: 'yearly', label: 'Every year', rule: 'FREQ=YEARLY' },
  { key: 'custom', label: 'Custom (RRULE)…', rule: '' },
];

export const categories = ['', 'school', 'work', 'medical', 'sport', 'social', 'travel', 'other'];

export const lengths = [
  { mins: 15, label: '15m' }, { mins: 30, label: '30m' }, { mins: 45, label: '45m' }, { mins: 60, label: '1h' },
  { mins: 90, label: '1½h' }, { mins: 120, label: '2h' }, { mins: 180, label: '3h' },
];

/** A recurrence rule as a preset (plus UNTIL date) when it is one, or as a custom rule. */
export function splitRule(rule?: string | null): { repeat: string; custom: string; until: string } {
  if (!rule) return { repeat: 'none', custom: '', until: '' };
  const parts = rule.split(';');
  const untilPart = parts.find((p) => p.toUpperCase().startsWith('UNTIL='));
  const rest = parts.filter((p) => !p.toUpperCase().startsWith('UNTIL=')).join(';').toUpperCase();
  const preset = presets.find((p) => p.rule && p.rule === rest);
  const u = untilPart?.slice(6) ?? '';
  const until = u.length >= 8 ? `${u.slice(0, 4)}-${u.slice(4, 6)}-${u.slice(6, 8)}` : '';
  return preset ? { repeat: preset.key, custom: '', until } : { repeat: 'custom', custom: rule, until: '' };
}

export function fromEvent(e: Partial<CalendarEvent>, start: string, end: string): Form {
  const s = parse(start);
  const en = parse(end);
  const allDay = e.allDay ?? false;
  const endShown = allDay ? addDays(en, -1) : en;
  const r = splitRule(e.recurrence);
  return {
    title: e.title ?? '', members: e.members ?? [], allDay, busy: e.busy ?? null,
    date: dateKey(s), startTime: hhmm(s), endDate: dateKey(endShown), endTime: hhmm(en),
    repeat: r.repeat, customRule: r.custom, until: r.until,
    location: e.placeId ?? (e.address ? ADDRESS : ''), address: e.address ?? '',
    kind: e.kind ?? 'normal', supervised: e.supervised ?? false, kidsAlong: e.kidsAlong ?? false,
    transport: e.transport ?? '', transportNote: e.transportNote ?? '', driverOut: e.driverOut ?? '', driverBack: e.driverBack ?? '',
    category: e.category ?? '', important: e.important ?? false, notes: e.notes ?? '', followUp: e.followUp ?? '',
    travelIn: e.travelIn?.toString() ?? '', travelOut: e.travelOut?.toString() ?? '',
    checklist: e.checklist ?? [],
    remindMinutes: e.remindMinutes ?? [],
    inFeed: e.inFeed ?? null,
  };
}

const startOf = (f: Form) => parse(`${f.date}T${f.startTime}:00`);
const endOf = (f: Form) => parse(`${f.endDate || f.date}T${f.endTime}:00`);
const nextDay = (date: string) => dateKey(addDays(parse(date), 1));

/** Length in minutes; null for all-day events. */
export const formDuration = (f: Form): number | null => (f.allDay ? null : (endOf(f).getTime() - startOf(f).getTime()) / 60000);

export const hasLocation = (f: Form) => f.location !== '' && f.location !== 'home';

/** Kids need rides to events away from home; supervised ones (school, practice) even when no place is set. */
export const needsRides = (f: Form, children: Set<string>) =>
  f.members.some((m) => children.has(m)) && f.location !== 'home' && (hasLocation(f) || f.supervised);

/** "ends next day" / "ends Tue 4 Nov" for events that end on a later date. */
export const endsLabel = (f: Form, shortDate: (s: string) => string) =>
  f.endDate === nextDay(f.date) ? 'ends next day' : `ends ${shortDate(f.endDate)}`;

/** A new start date: the end moves by the same number of days so the event keeps its length. */
export function withStartDate(f: Form, date: string): Form {
  const shift = Math.round((parse(date).getTime() - parse(f.date).getTime()) / 86400000);
  return { ...f, date, endDate: dateKey(addDays(parse(f.endDate || f.date), shift)) };
}

/** A new start time: the end moves with it, keeping the length. */
export function withStartTime(f: Form, time: string): Form {
  const len = endOf(f).getTime() - startOf(f).getTime();
  const end = new Date(parse(`${f.date}T${time}:00`).getTime() + Math.max(len, 0));
  return { ...f, startTime: time, endDate: dateKey(end), endTime: hhmm(end) };
}

/**
 * A new end time. Same-day or overnight events get the end date that puts it after the start;
 * longer multi-day events keep the end date the person chose.
 */
export function withEndTime(f: Form, time: string): Form {
  const next = nextDay(f.date);
  if (f.endDate !== f.date && f.endDate !== next) return { ...f, endTime: time };
  return { ...f, endTime: time, endDate: time > f.startTime ? f.date : next };
}

/** End the event `mins` after it starts. */
export function withLength(f: Form, mins: number): Form {
  const end = new Date(startOf(f).getTime() + mins * 60000);
  return { ...f, endDate: dateKey(end), endTime: hhmm(end) };
}

/** Whether the end time picker should count from the start (same-day or overnight events). */
export const endCountsFromStart = (f: Form) => f.endDate === f.date || f.endDate === nextDay(f.date);

/**
 * The event to save. `seriesStart` is set when a change applies to a whole repeating series:
 * it keeps the series' first date and applies the new times and length.
 */
export function toEvent(form: Form, opts: { rides: boolean; seriesStart?: string }): Partial<CalendarEvent> {
  const { rides } = opts;
  let start = form.allDay ? `${form.date}T00:00:00` : `${form.date}T${form.startTime}:00`;
  let end = form.allDay ? `${nextDay(form.endDate || form.date)}T00:00:00` : `${form.endDate || form.date}T${form.endTime}:00`;
  if (opts.seriesStart) {
    const duration = parse(end).getTime() - parse(start).getTime();
    const first = dateKey(parse(opts.seriesStart));
    start = form.allDay ? `${first}T00:00:00` : `${first}T${form.startTime}:00`;
    end = stamp(new Date(parse(start).getTime() + duration));
  }
  let recurrence: string | null = null;
  if (form.repeat === 'custom') recurrence = form.customRule.trim() || null;
  else if (form.repeat !== 'none') {
    recurrence = presets.find((p) => p.key === form.repeat)!.rule;
    if (form.until) recurrence += `;UNTIL=${form.until.replaceAll('-', '')}`;
  }
  const placeId = form.location && form.location !== ADDRESS ? form.location : null;
  return {
    title: form.title, members: form.members, allDay: form.allDay, busy: form.allDay ? form.busy : null, start, end, recurrence,
    placeId, address: form.location === ADDRESS ? form.address : null,
    kind: form.kind, supervised: form.supervised, kidsAlong: form.kidsAlong,
    transport: rides && form.transport ? form.transport : null,
    transportNote: form.transport === 'arranged' ? form.transportNote : null,
    driverOut: rides && form.driverOut ? form.driverOut : null,
    driverBack: rides && form.driverBack ? form.driverBack : null,
    category: form.category || null, important: form.important, notes: form.notes || null, followUp: form.followUp.trim() || null,
    travelIn: form.travelIn === '' ? null : Number(form.travelIn), travelOut: form.travelOut === '' ? null : Number(form.travelOut),
    remindMinutes: form.remindMinutes,
    inFeed: form.inFeed === null || form.inFeed === defaultInFeed(form) ? null : form.inFeed,
    checklist: form.checklist.filter((i) => i.text.trim()),
  };
}
