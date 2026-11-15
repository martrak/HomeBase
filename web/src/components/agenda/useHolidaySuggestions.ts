import { useMemo, useState } from 'react';
import type { Holiday } from '../../api';
import { dismissSuggestion, dismissedSuggestions, usHolidays } from '../../holidays';
import { addDays, dateKey } from '../../time';

export interface Suggestion { date: string; name: string }

/** How far ahead unset holidays are asked about up top. */
const PROMPT_DAYS = 21;

/**
 * US holidays not yet entered, offered on their day, and the ones in the next three weeks asked about up top
 * (easy to miss in the day list). "Not off" dismisses one on this device.
 */
export function useHolidaySuggestions({ from, to, today, holidays }: { from: Date; to: Date; today: Date; holidays: Holiday[] | null }) {
  const [dismissed, setDismissed] = useState(dismissedSuggestions);

  const suggestions = useMemo(() => {
    const map = new Map<string, string>();
    for (let y = from.getFullYear(); y <= to.getFullYear(); y++) for (const s of usHolidays(y)) map.set(s.date, s.name);
    return map;
  }, [from, to]);

  const unsetSoon = useMemo(() => {
    if (!holidays) return [];
    const list: Suggestion[] = [];
    for (let i = 0; i <= PROMPT_DAYS; i++) {
      const key = dateKey(addDays(today, i));
      const name = suggestions.get(key);
      if (name && !dismissed.has(key) && !holidays.some((h) => h.start <= key && h.end >= key)) list.push({ date: key, name });
    }
    return list;
  }, [holidays, suggestions, dismissed, today]);

  /** The suggestion to show on a day, if any. */
  const suggestionFor = (day: Date, dayHolidays: Holiday[]): string | undefined => {
    const key = dateKey(day);
    return dayHolidays.length === 0 && !dismissed.has(key) && day >= today ? suggestions.get(key) : undefined;
  };

  const dismiss = (date: string) => {
    dismissSuggestion(date);
    setDismissed(dismissedSuggestions());
  };

  return { unsetSoon, suggestionFor, dismiss };
}
