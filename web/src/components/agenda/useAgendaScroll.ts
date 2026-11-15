import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';
import { addDays, dateKey, parse } from '../../time';

/** The agenda stops growing past this many days; the date picker still jumps anywhere. */
const MAX_DAYS = 380;

export interface DayRange {
  from: Date;
  to: Date;
  /** The range is as long as it grows by scrolling. */
  atLimit: boolean;
  setFrom: React.Dispatch<React.SetStateAction<Date>>;
  setTo: React.Dispatch<React.SetStateAction<Date>>;
}

/** The loaded days, [from, to): six weeks from today to start with. */
export function useDayRange(today: Date): DayRange {
  const [from, setFrom] = useState(today);
  const [to, setTo] = useState(() => addDays(today, 42));
  const atLimit = (to.getTime() - from.getTime()) / 86400000 >= MAX_DAYS;
  return { from, to, atLimit, setFrom, setTo };
}

/**
 * The scrolling day list: jump to a date (growing the range to reach it), load earlier days without the
 * view jumping, grow at the bottom on scroll, and T for today. `ready` holds jumps until the data is in,
 * so the target lands where it ends up once heights are final.
 */
export function useAgendaScroll({ today, range, ready, loading }: { today: Date; range: DayRange; ready: boolean; loading: boolean }) {
  const { from, to, atLimit, setFrom, setTo } = range;
  const [pendingScroll, setPendingScroll] = useState<string | null>(dateKey(today));
  const scroller = useRef<HTMLDivElement>(null);
  const dayRefs = useRef(new Map<string, HTMLElement>());
  const keepScroll = useRef<number | null>(null);

  const scrollToDate = useCallback((key: string) => {
    const d = parse(key);
    if (d < from) setFrom(addDays(d, -7));
    if (d >= to) setTo(addDays(d, 28));
    setPendingScroll(key);
  }, [from, to, setFrom, setTo]);

  useLayoutEffect(() => {
    if (pendingScroll && ready) {
      const el = dayRefs.current.get(pendingScroll);
      if (el) {
        el.scrollIntoView({ block: 'start' });
        setPendingScroll(null);
      }
    }
    if (keepScroll.current !== null && scroller.current) {
      scroller.current.scrollTop += scroller.current.scrollHeight - keepScroll.current;
      keepScroll.current = null;
    }
  });

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      const t = e.target as HTMLElement;
      if (t.closest('input, textarea, select, .xterm, [contenteditable]')) return;
      if (e.key === 't' || e.key === 'T') scrollToDate(dateKey(today));
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [scrollToDate, today]);

  const onScroll = () => {
    const el = scroller.current;
    if (!el || loading) return;
    if (el.scrollHeight - el.scrollTop - el.clientHeight < 800 && !atLimit) setTo((t) => addDays(t, 28));
  };

  const loadEarlier = () => {
    keepScroll.current = scroller.current?.scrollHeight ?? null;
    setFrom((f) => addDays(f, -28));
  };

  const dayRef = useCallback((key: string) => (el: HTMLElement | null) => {
    if (el) dayRefs.current.set(key, el);
    else dayRefs.current.delete(key);
  }, []);

  return { scroller, dayRef, scrollToDate, loadEarlier, onScroll };
}
