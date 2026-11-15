import { dateKey } from './time';

/** nth weekday (0 = Sunday) of a month; n = -1 for the last one. */
function nthWeekday(year: number, month: number, weekday: number, n: number): Date {
  if (n > 0) {
    const first = new Date(year, month, 1);
    return new Date(year, month, 1 + ((weekday - first.getDay() + 7) % 7) + (n - 1) * 7);
  }
  const last = new Date(year, month + 1, 0);
  return new Date(year, month, last.getDate() - ((last.getDay() - weekday + 7) % 7));
}

/**
 * Common US holidays for a year, as suggestions only — schools and employers differ, so nothing is added
 * until someone taps one and says who's off.
 */
export function usHolidays(year: number): { date: string; name: string }[] {
  const thanksgiving = nthWeekday(year, 10, 4, 4);
  const list: [Date, string][] = [
    [new Date(year, 0, 1), "New Year's Day"],
    [nthWeekday(year, 0, 1, 3), 'Martin Luther King Jr. Day'],
    [nthWeekday(year, 1, 1, 3), "Presidents' Day"],
    [nthWeekday(year, 4, 1, -1), 'Memorial Day'],
    [new Date(year, 5, 19), 'Juneteenth'],
    [new Date(year, 6, 4), 'Independence Day'],
    [nthWeekday(year, 8, 1, 1), 'Labor Day'],
    [nthWeekday(year, 9, 1, 2), "Columbus / Indigenous Peoples' Day"],
    [new Date(year, 10, 11), 'Veterans Day'],
    [thanksgiving, 'Thanksgiving'],
    [new Date(year, 10, thanksgiving.getDate() + 1), 'Day after Thanksgiving'],
    [new Date(year, 11, 24), 'Christmas Eve'],
    [new Date(year, 11, 25), 'Christmas Day'],
    [new Date(year, 11, 31), "New Year's Eve"],
  ];
  return list.map(([d, name]) => ({ date: dateKey(d), name }));
}

const DISMISSED = 'hb.dismissedHolidays';

export function dismissedSuggestions(): Set<string> {
  try { return new Set(JSON.parse(localStorage.getItem(DISMISSED) ?? '[]') as string[]); } catch { return new Set(); }
}

export function dismissSuggestion(date: string) {
  try {
    const s = dismissedSuggestions();
    s.add(date);
    localStorage.setItem(DISMISSED, JSON.stringify([...s]));
  } catch { /* per-device convenience only */ }
}
