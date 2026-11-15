import { useEffect, useState } from 'react';
import type { Occ } from '../../api';
import { useApp } from '../../state';
import type { Slot } from './dayItems';

/** Events and time slots Claude pointed at, drawn highlighted for a while. */
export interface Highlight { ids: Set<string>; slots: Slot[] }

const none: Highlight = { ids: new Set(), slots: [] };
const HIGHLIGHT_MS = 20000;

/** Follows commands from Claude's UI tools: show a date, set the member filter, highlight events or slots. */
export function useUiCommands({ scrollToDate, setFilter, occurrences }: {
  scrollToDate: (date: string) => void;
  setFilter: (members: string[]) => void;
  occurrences: Occ[] | undefined;
}): Highlight {
  const app = useApp();
  const [highlight, setHighlight] = useState<Highlight>(none);
  useEffect(() => app.onUi((cmd) => {
    if (cmd.type === 'show_date') scrollToDate(cmd.payload.date);
    if (cmd.type === 'set_filter') setFilter(cmd.payload.members);
    if (cmd.type === 'highlight') {
      const { eventIds, slots } = cmd.payload;
      setHighlight({ ids: new Set(eventIds), slots });
      const first = slots[0]?.start ?? occurrences?.find((o) => eventIds.includes(o.id) || eventIds.includes(o.eventId))?.start;
      if (first) scrollToDate(first.slice(0, 10));
      window.setTimeout(() => setHighlight(none), HIGHLIGHT_MS);
    }
  }), [app, scrollToDate, setFilter, occurrences]);
  return highlight;
}
