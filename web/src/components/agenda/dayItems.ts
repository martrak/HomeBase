import type { Agenda, Holiday, ImportantDate, Member, Occ, Problem } from '../../api';
import { isGap } from '../../problems';
import { addDays, dateKey, isoWeek, monthLabel, parse, startOfDay } from '../../time';

export interface Slot { start: string; end: string }

export type Item =
  | { type: 'event'; key: string; sort: number; occ: Occ; ghost?: string; removed?: string }
  | { type: 'problem'; key: string; sort: number; problem: Problem }
  | { type: 'free'; key: string; sort: number; start: string; end: string };

/** Everything shown on one day of the agenda. */
export interface DayContent {
  /** Events, proposed (ghost) events, problems and free slots, in time order. */
  items: Item[];
  birthdays: ImportantDate[];
  holidays: Holiday[];
  /** Caregiver-only events: when a caregiver can't help, shown as a quiet line rather than full rows. */
  caregiverBusy: Occ[];
}

export interface AgendaIndex {
  /** Keyed by dateKey, one entry per day in the loaded range. */
  days: Map<string, DayContent>;
  /** Occurrences in an open conflict. */
  conflictIds: Set<string>;
  /** Occurrences of repeating events. */
  recurringIds: Set<string>;
}

type MemberLookup = (id: string) => Member | undefined;

export const isCaregiverOnly = (o: Occ, member: MemberLookup) =>
  o.members.length > 0 && o.members.every((id) => { const r = member(id)?.role; return r === 'caregiver' || r === 'friend'; });

export const isEmptyDay = (d: DayContent) =>
  d.items.length === 0 && d.birthdays.length === 0 && d.holidays.length === 0 && d.caregiverBusy.length === 0;

export const hasOpenProblem = (d: DayContent) => d.items.some((i) => i.type === 'problem' && !i.problem.resolved);

/**
 * Sorts the agenda's data into days, in one pass over it. Each day is one that [start, end) overlaps
 * (same rule as overlapsDay); all-day items sort first, and anything that began on an earlier day sorts from midnight.
 */
export function indexAgenda(data: Agenda | null, opts: { from: Date; to: Date; filter: string[]; freeSlots: Slot[]; member: MemberLookup }): AgendaIndex {
  const { from, to, filter, freeSlots, member } = opts;
  const days = new Map<string, DayContent>();
  for (let d = from; d < to; d = addDays(d, 1)) days.set(dateKey(d), { items: [], birthdays: [], holidays: [], caregiverBusy: [] });
  const conflictIds = new Set<string>();
  const recurringIds = new Set<string>();
  if (!data) return { days, conflictIds, recurringIds };

  const visible = (members: string[]) => filter.length === 0 || members.some((m) => filter.includes(m));
  const each = (start: string, end: string, fn: (day: DayContent, dayStart: number) => void) => {
    const e = parse(end).getTime();
    let d = startOfDay(parse(start));
    if (d < from) d = from;
    for (; d.getTime() < e; d = addDays(d, 1)) {
      const day = days.get(dateKey(d));
      if (!day) break;
      fn(day, d.getTime());
    }
  };
  const sortOf = (start: string, allDay: boolean, dayStart: number) => (allDay ? -1 : Math.max(parse(start).getTime(), dayStart));
  const removed = new Map(data.ghosts.filter((g) => g.change === 'remove').map((g) => [g.occurrence.id, g.proposalId]));

  for (const occ of data.occurrences) {
    if (occ.recurring) recurringIds.add(occ.id);
    if (isCaregiverOnly(occ, member)) {
      if (filter.length === 0) each(occ.start, occ.end, (day) => day.caregiverBusy.push(occ));
    } else if (visible(occ.members)) {
      each(occ.start, occ.end, (day, ds) => day.items.push({ type: 'event', key: occ.id, sort: sortOf(occ.start, occ.allDay, ds), occ, removed: removed.get(occ.id) }));
    }
  }
  for (const g of data.ghosts) {
    const occ = g.occurrence;
    if (g.change !== 'add' || !visible(occ.members)) continue;
    each(occ.start, occ.end, (day, ds) => day.items.push({ type: 'event', key: `ghost-${g.proposalId}-${occ.id}`, sort: sortOf(occ.start, occ.allDay, ds), occ, ghost: g.proposalId }));
  }
  for (const p of data.problems) {
    if (!isGap(p) && !p.resolved) p.occurrenceIds.forEach((id) => conflictIds.add(id));
    if (!visible(p.members)) continue;
    const key = `p-${p.kind}-${p.start}-${p.members.join()}-${p.leg ?? ''}`;
    each(p.start, p.end, (day, ds) => day.items.push({ type: 'problem', key, sort: sortOf(p.start, false, ds) + 1, problem: p }));
  }
  for (const s of freeSlots) {
    each(s.start, s.end, (day, ds) => day.items.push({ type: 'free', key: `f-${s.start}`, sort: sortOf(s.start, false, ds) + 2, start: s.start, end: s.end }));
  }
  for (const b of data.important ?? []) {
    if (b.kind === 'birthday') days.get(dateKey(parse(b.date)))?.birthdays.push(b);
  }
  for (const h of data.holidays ?? []) {
    for (const [key, day] of days) if (h.start <= key && h.end >= key) day.holidays.push(h);
  }
  for (const day of days.values()) day.items.sort((a, b) => a.sort - b.sort);
  return { days, conflictIds, recurringIds };
}

export interface Separator { kind: 'month' | 'week'; label: string }

/** Month headers where the month changes and week headers on Sundays, over the days actually shown. */
export function separators(shown: Date[]): Map<string, Separator> {
  const out = new Map<string, Separator>();
  let lastMonth = -1;
  let lastWeek = -1;
  for (const day of shown) {
    const month = day.getMonth();
    // Weeks run Sunday to Saturday, each numbered as the ISO week of its Monday.
    const week = isoWeek(addDays(day, 1));
    if (month !== lastMonth) {
      out.set(dateKey(day), { kind: 'month', label: monthLabel(day) });
      lastMonth = month;
      lastWeek = week;
    } else if (week !== lastWeek && day.getDay() === 0) {
      out.set(dateKey(day), { kind: 'week', label: `Week ${week}` });
      lastWeek = week;
    }
  }
  return out;
}
