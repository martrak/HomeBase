import { createContext, useContext } from 'react';
import type { Bootstrap, CalendarEvent, ImportantDate, Member, Occ, Problem } from './api';

/** What a prompt in the composer is about: one event occurrence, a day (yyyy-mm-dd), or an important date coming up. */
export type AskTarget = { kind: 'event'; occ: Occ } | { kind: 'day'; date: string } | { kind: 'date'; item: ImportantDate }
  | { kind: 'holiday'; name: string; date: string };

export type UiCommand =
  | { type: 'show_date'; payload: { date: string } }
  | { type: 'highlight'; payload: { eventIds: string[]; slots: { start: string; end: string }[] } }
  | { type: 'set_filter'; payload: { members: string[] } };

/** What the event sheet is opened for. */
export type SheetRequest =
  | { mode: 'new'; draft?: Partial<CalendarEvent> }
  | { mode: 'edit'; occurrence: Occ }
  | { mode: 'proposal'; proposalId: string; draft: CalendarEvent; onSave: (e: CalendarEvent) => void };

export interface AppContextValue {
  boot: Bootstrap;
  member: (id: string) => Member | undefined;
  /** Bumped whenever the store changes, so views refetch. */
  version: number;
  reloadBoot: () => Promise<void>;
  openSheet: (req: SheetRequest) => void;
  askClaude: (text: string) => Promise<void>;
  /** Open the assistant with a prompt started about this event; the person finishes typing it. */
  askAbout: (occ: Occ) => void;
  /** Same, about a whole day (yyyy-mm-dd). */
  askAboutDay: (date: string) => void;
  /** Same, about an important date coming up (a birthday, a flagged event). */
  askAboutDate: (item: ImportantDate) => void;
  /** Same, about a public holiday coming up that isn't set up yet (who's off?). */
  askAboutHoliday: (name: string, date: string) => void;
  /** What a prompt is being started about (consumed by the composer), with a nonce so repeats re-trigger. */
  asking: { about: AskTarget; nonce: number } | null;
  clearAsking: () => void;
  /** Open a new care event for a gap, optionally with a caregiver already picked. */
  planCare: (p: Problem, caregiverId?: string) => void;
  toast: (text: string, kind?: 'ok' | 'error') => void;
  onUi: (fn: (c: UiCommand) => void) => () => void;
  showAssistant: () => void;
  openSettings: (tab?: string) => void;
  /** This account can only look at this household: no adding, changing or asking the assistant. */
  readOnly: boolean;
}

export const AppContext = createContext<AppContextValue | null>(null);

export function useApp(): AppContextValue {
  const v = useContext(AppContext);
  if (!v) throw new Error('AppContext missing');
  return v;
}

export function errorText(e: unknown): string {
  return e instanceof Error ? e.message : String(e);
}
