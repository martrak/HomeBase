import { ChevronUp } from 'lucide-react';
import { useMemo, useState } from 'react';
import type { Holiday } from '../../api';
import { useStoredFlag } from '../../hooks/useStoredFlag';
import { useApp } from '../../state';
import { dateKey, parse, startOfDay } from '../../time';
import { HolidaySheet } from '../HolidaySheet';
import { AgendaFilters, type AgendaView } from './AgendaFilters';
import { AgendaTopbar } from './AgendaTopbar';
import { DaySection } from './DaySection';
import { HolidayPrompt } from './HolidayPrompt';
import { TodayStrip } from './TodayStrip';
import { hasOpenProblem, indexAgenda, isEmptyDay, separators } from './dayItems';
import { useAgendaData, useFreeSlots, useTodayInfo } from './useAgendaData';
import { useAgendaScroll, useDayRange } from './useAgendaScroll';
import { useHolidaySuggestions } from './useHolidaySuggestions';
import { useUiCommands } from './useUiCommands';
import './Agenda.css';

/** The scrolling day-by-day calendar. */
export function Agenda({ narrow, onGrid, assistantCollapsed, onToggleAssistant }: { narrow: boolean; onGrid: () => void; assistantCollapsed: boolean; onToggleAssistant: () => void }) {
  const app = useApp();
  const { boot } = app;
  const today = useMemo(() => startOfDay(parse(boot.now)), [boot.now]);
  const family = useMemo(() => boot.members.filter((m) => m.role === 'adult' || m.role === 'child'), [boot.members]);

  const [filter, setFilter] = useState<string[]>([]);
  const [problemsOnly, setProblemsOnly] = useState(false);
  const [hideEmpty, setHideEmpty] = useStoredFlag('hb.hideEmpty');
  const [freeMinutes, setFreeMinutes] = useState(0);
  const [holidayEdit, setHolidayEdit] = useState<Partial<Holiday> | null>(null);
  const view: AgendaView = { filter, problemsOnly, hideEmpty, freeMinutes };
  const changeView = (patch: Partial<AgendaView>) => {
    if (patch.filter) setFilter(patch.filter);
    if (patch.problemsOnly !== undefined) setProblemsOnly(patch.problemsOnly);
    if (patch.hideEmpty !== undefined) setHideEmpty(patch.hideEmpty);
    if (patch.freeMinutes !== undefined) setFreeMinutes(patch.freeMinutes);
  };

  const range = useDayRange(today);
  const { from, to } = range;
  const { data, loading } = useAgendaData(from, to);
  const todayInfo = useTodayInfo();
  const freeSlots = useFreeSlots(freeMinutes, filter.length > 0 ? filter : family.map((m) => m.id), from, to);
  const scroll = useAgendaScroll({ today, range, ready: !!data, loading });
  const highlight = useUiCommands({ scrollToDate: scroll.scrollToDate, setFilter, occurrences: data?.occurrences });
  const holidays = useHolidaySuggestions({ from, to, today, holidays: data ? data.holidays ?? [] : null });

  const index = useMemo(() => indexAgenda(data, { from, to, filter, freeSlots, member: app.member }), [data, from, to, filter, freeSlots, app.member]);

  // Days hidden by "problems only" or "hide empty days" (never today), and the month/week headers over what's left.
  const shown = useMemo(() => {
    const todayKey = dateKey(today);
    const list: Date[] = [];
    for (const [key, content] of index.days) {
      if (key !== todayKey && ((problemsOnly && !hasOpenProblem(content)) || (hideEmpty && isEmptyDay(content)))) continue;
      list.push(parse(key));
    }
    return list;
  }, [index, problemsOnly, hideEmpty, today]);
  const seps = useMemo(() => separators(shown), [shown]);

  const freeFor = filter.length ? filter.map((f) => app.member(f)?.name).join(', ') : 'everyone';

  return (
    <div className="agenda">
      <AgendaTopbar today={today} narrow={narrow} onGrid={onGrid} assistantCollapsed={assistantCollapsed} onToggleAssistant={onToggleAssistant} onJump={scroll.scrollToDate} />
      <AgendaFilters family={family} view={view} onChange={changeView} />
      <TodayStrip info={todayInfo} onJump={scroll.scrollToDate} />
      {!app.readOnly && <HolidayPrompt items={holidays.unsetSoon} today={today} onJump={scroll.scrollToDate}
        onSetUp={(s) => setHolidayEdit({ name: s.name, start: s.date, end: s.date })} onDismiss={holidays.dismiss} />}

      <div className="days" ref={scroll.scroller} onScroll={scroll.onScroll}>
        <button className="earlier" onClick={scroll.loadEarlier}><ChevronUp aria-hidden /> Show earlier days</button>
        {shown.map((day) => {
          const key = dateKey(day);
          const content = index.days.get(key)!;
          return (
            <DaySection key={key} day={day} dayKey={key} isToday={key === dateKey(today)} past={day < today}
              content={content} separator={seps.get(key)} suggestion={holidays.suggestionFor(day, content.holidays)}
              conflictIds={index.conflictIds} recurringIds={index.recurringIds} highlight={highlight}
              freeActive={freeSlots.length > 0} freeFor={freeFor} sectionRef={scroll.dayRef(key)}
              onEditHoliday={setHolidayEdit} onDismissSuggestion={holidays.dismiss} />
          );
        })}
        {holidayEdit && <HolidaySheet holiday={holidayEdit} onClose={() => setHolidayEdit(null)} />}
        <div className="more">{loading ? 'Loading…' : range.atLimit ? 'Use the date picker to go further.' : ''}</div>
      </div>
    </div>
  );
}
