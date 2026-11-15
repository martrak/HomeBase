import { useEffect, useState } from 'react';
import { api, type Agenda, type Today } from '../../api';
import { errorText, useApp } from '../../state';
import { dateKey } from '../../time';
import type { Slot } from './dayItems';

/** The agenda for [from, to), refetched whenever the store changes. */
export function useAgendaData(from: Date, to: Date): { data: Agenda | null; loading: boolean } {
  const app = useApp();
  const [data, setData] = useState<Agenda | null>(null);
  const [loading, setLoading] = useState(false);
  useEffect(() => {
    let cancelled = false;
    setLoading(true);
    api.agenda(dateKey(from), dateKey(to))
      .then((d) => { if (!cancelled) setData(d); })
      .catch((e) => app.toast(errorText(e), 'error'))
      .finally(() => { if (!cancelled) setLoading(false); });
    return () => { cancelled = true; };
  }, [from, to, app.version]); // eslint-disable-line react-hooks/exhaustive-deps
  return { data, loading };
}

/** Today's summary, refreshed every minute. */
export function useTodayInfo(): Today | null {
  const { version } = useApp();
  const [info, setInfo] = useState<Today | null>(null);
  useEffect(() => {
    const load = () => api.today().then(setInfo).catch(() => {});
    load();
    const t = window.setInterval(load, 60000);
    return () => window.clearInterval(t);
  }, [version]);
  return info;
}

/** Times all of `members` are free for at least `minutes` (none when minutes is 0). */
export function useFreeSlots(minutes: number, members: string[], from: Date, to: Date): Slot[] {
  const app = useApp();
  const [slots, setSlots] = useState<Slot[]>([]);
  const who = members.join();
  useEffect(() => {
    if (!minutes) { setSlots([]); return; }
    api.freeTime(members, `${dateKey(from)}T00:00:00`, `${dateKey(to)}T00:00:00`, minutes)
      .then((r) => setSlots(r.slots))
      .catch((e) => app.toast(errorText(e), 'error'));
  }, [minutes, who, from, to, app.version]); // eslint-disable-line react-hooks/exhaustive-deps
  return slots;
}
