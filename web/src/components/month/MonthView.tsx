import { Cake, ChevronDown, ChevronUp, List, Plus, Settings, TriangleAlert } from 'lucide-react';
import { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import type { Occ } from '../../api';
import { useApp } from '../../state';
import { addDays, dateKey, dayNames, longDayLabel, parse, range, startOfDay, timeStr } from '../../time';
import { MemberChips } from '../Chips';
import { Sheet } from '../Sheet';
import { hasOpenProblem, indexAgenda, type DayContent } from '../agenda/dayItems';
import { useAgendaData } from '../agenda/useAgendaData';
import './MonthView.css';

// Height of one event line and of a cell's date row, in px (kept in step with MonthView.css).
const LINE = 17;
const HEAD = 23;

// Three weeks fill the screen; the rest scroll. It starts a few weeks back, with this week at the top, and loads
// further ahead as the end comes near.
const VISIBLE = 3;
const BEFORE = 4;
const AHEAD = 26;
// Weeks run Sunday to Saturday here, like a wall calendar.
const sundayOf = (d: Date) => addDays(startOfDay(d), -d.getDay());
const weekdays = [dayNames[6], ...dayNames.slice(0, 6)];
const shortMonth = (d: Date) => d.toLocaleString('en', { month: 'short' });

/** "Nov 23 – Dec 12, 2026": the span on screen. */
function spanLabel(from: Date, last: Date): string {
  const a = `${shortMonth(from)} ${from.getDate()}`;
  const b = `${shortMonth(last)} ${last.getDate()}`;
  return from.getFullYear() === last.getFullYear() ? `${a} – ${b}, ${last.getFullYear()}` : `${a}, ${from.getFullYear()} – ${b}, ${last.getFullYear()}`;
}

/** The events shown on a day: the real ones, not the assistant's proposals. */
const eventsOf = (c: DayContent | undefined): Occ[] =>
  c ? c.items.flatMap((i) => (i.type === 'event' && !i.ghost ? [i.occ] : [])) : [];

/** The calendar as weeks from Sunday, three to a screen and scrolling, filling the screen. Tapping a day lists it in full. */
export function MonthView({ onAgenda }: { onAgenda: () => void }) {
  const app = useApp();
  const today = useMemo(() => startOfDay(parse(app.boot.now)), [app.boot.now]);
  const thisWeek = useMemo(() => sundayOf(today), [today]);
  const [ahead, setAhead] = useState(AHEAD);
  const [peek, setPeek] = useState<string | null>(null);

  const weeks = BEFORE + ahead;
  const { from, to } = useMemo(() => {
    const from = addDays(thisWeek, -BEFORE * 7);
    return { from, to: addDays(from, weeks * 7) };
  }, [thisWeek, weeks]);
  const { data } = useAgendaData(from, to);
  const index = useMemo(() => indexAgenda(data, { from, to, filter: [], freeSlots: [], member: app.member }), [data, from, to, app.member]);

  // A row is a third of the grid's height (less the lines between); that sets how many event lines fit in a cell.
  const grid = useRef<HTMLDivElement>(null);
  const [rowH, setRowH] = useState(0);
  useEffect(() => {
    const el = grid.current;
    if (!el) return;
    const ro = new ResizeObserver(() => setRowH((el.clientHeight - (VISIBLE - 1)) / VISIBLE));
    ro.observe(el);
    return () => ro.disconnect();
  }, []);
  const lines = Math.max(1, Math.floor((rowH - HEAD - 2) / LINE));

  // A week's row plus the 1px line under it.
  const stride = rowH + 1;
  // The week at the top of the screen, counted from `from`.
  const [top, setTop] = useState(BEFORE);
  const scrollToWeek = (w: number, smooth = true) => grid.current?.scrollTo({ top: w * stride, behavior: smooth ? 'smooth' : 'auto' });
  // Open on this week, and stay on the same week when a resize (or turning the phone) changes the row height.
  const topRef = useRef(top);
  topRef.current = top;
  useLayoutEffect(() => { if (rowH) scrollToWeek(topRef.current, false); }, [rowH]); // eslint-disable-line react-hooks/exhaustive-deps
  const onScroll = () => {
    const el = grid.current;
    if (!el || !rowH) return;
    setTop(Math.round(el.scrollTop / stride));
    // Near the end: load another quarter ahead.
    if (el.scrollTop + el.clientHeight > el.scrollHeight - rowH * VISIBLE) setAhead((a) => (BEFORE + a === weeks ? a + 13 : a));
  };

  const todayKey = dateKey(today);
  const cells: Date[] = [];
  for (let d = from; d < to; d = addDays(d, 1)) cells.push(d);
  const shownFrom = addDays(from, top * 7);

  return (
    <div className="month">
      <header className="month-bar">
        <button className="btn ghost month-nav" onClick={() => scrollToWeek(Math.max(0, top - VISIBLE))} aria-label="Earlier weeks"><ChevronUp aria-hidden /></button>
        <button className="btn ghost month-nav" onClick={() => scrollToWeek(top + VISIBLE)} aria-label="Later weeks"><ChevronDown aria-hidden /></button>
        <h1 className="month-title">{spanLabel(shownFrom, addDays(shownFrom, VISIBLE * 7 - 1))}</h1>
        <span className="spacer" />
        {top !== BEFORE && <button className="btn small" onClick={() => scrollToWeek(BEFORE)}>Today</button>}
        {!app.readOnly && (
          <button className="btn small primary" onClick={() => app.openSheet({ mode: 'new', draft: { start: `${todayKey}T09:00:00` } })}>
            <Plus aria-hidden /><span className="lbl"> Event</span>
          </button>
        )}
        <button className="btn small" onClick={onAgenda} title="Back to the agenda"><List aria-hidden /><span className="lbl"> Agenda</span></button>
        <button className="btn ghost month-nav" onClick={() => app.openSettings()} aria-label="Settings"><Settings aria-hidden /></button>
      </header>
      <div className="month-weekdays">{weekdays.map((d) => <span key={d.key}>{d.abbr}</span>)}</div>
      <div className="month-grid" ref={grid} onScroll={onScroll} style={rowH ? { gridAutoRows: `${rowH}px` } : undefined}>
        {cells.map((day, i) => {
          const key = dateKey(day);
          const content = index.days.get(key);
          const events = eventsOf(content);
          const holiday = content?.holidays[0];
          const room = lines - (holiday ? 1 : 0);
          const shown = events.length > room ? events.slice(0, Math.max(0, room - 1)) : events;
          const more = events.length - shown.length;
          const cls = ['m-day', i % 7 === 0 ? 'week-start' : '', day.getDate() === 1 ? 'first' : '', key === todayKey ? 'today' : '', day < today ? 'past' : '',
            holiday ? 'holiday' : '', day.getDay() === 0 || day.getDay() === 6 ? 'weekend' : ''].join(' ');
          // The month is named on the 1st, and on the first day showing at the top.
          const named = day.getDate() === 1 || i === top * 7;
          return (
            <button key={key} className={cls} onClick={() => setPeek(key)} aria-label={longDayLabel(day)}>
              <span className="m-head">
                <span className="m-num">{named ? `${shortMonth(day)} ${day.getDate()}` : day.getDate()}</span>
                {(content?.birthdays.length ?? 0) > 0 && <Cake className="m-bday" aria-label="Birthday" />}
                {content && hasOpenProblem(content) && <TriangleAlert className="m-warn" aria-label="Needs attention" />}
              </span>
              {holiday && room >= 0 && <span className="m-holiday">{holiday.name}</span>}
              {shown.map((o) => <MonthEvent key={o.id} occ={o} />)}
              {more > 0 && <span className="m-more">+{more} more</span>}
            </button>
          );
        })}
      </div>
      {peek && <DayPeek dayKey={peek} content={index.days.get(peek)} onClose={() => setPeek(null)} />}
    </div>
  );
}

/** An event's colour: its first member's, as in the agenda. */
function useEventColor(occ: Occ): string | undefined {
  const app = useApp();
  return occ.members.map((id) => app.member(id)?.color).find(Boolean);
}

/** Children off for a holiday and nobody else going: not happening. */
function useSkipped(occ: Occ): boolean {
  const app = useApp();
  const off = occ.holidayOff ?? [];
  return off.length > 0 && !occ.members.some((m) => app.member(m)?.role === 'child' && !off.includes(m));
}

function MonthEvent({ occ }: { occ: Occ }) {
  const color = useEventColor(occ);
  const skipped = useSkipped(occ);
  const style = color ? { ['--c' as string]: color } : undefined;
  if (occ.allDay) return <span className={`m-ev all-day ${skipped ? 'skipped' : ''}`} style={style}>{occ.title}</span>;
  return (
    <span className={`m-ev ${skipped ? 'skipped' : ''}`} style={style}>
      <span className="m-dot" />
      <span className="m-time">{timeStr(parse(occ.start)).replace(/(am|pm)$/, (p) => p[0])}</span>
      <span className="m-title">{occ.title}</span>
    </span>
  );
}

/** One day in full, over the month: tap an event to open it. */
function DayPeek({ dayKey, content, onClose }: { dayKey: string; content: DayContent | undefined; onClose: () => void }) {
  const app = useApp();
  const events = eventsOf(content);
  const open = (o: Occ) => { onClose(); app.openSheet({ mode: 'edit', occurrence: o }); };
  return (
    <Sheet title={longDayLabel(parse(dayKey))} onClose={onClose} variant="dialog"
      footer={app.readOnly ? undefined : (
        <button className="btn primary" onClick={() => { onClose(); app.openSheet({ mode: 'new', draft: { start: `${dayKey}T09:00:00` } }); }}>
          <Plus aria-hidden /> Event on this day
        </button>
      )}>
      <div className="peek">
        {content?.holidays.map((h) => <div key={h.id} className="peek-note holiday">{h.name}</div>)}
        {content?.birthdays.map((b) => <div key={b.title} className="peek-note"><Cake aria-hidden /> {b.title}</div>)}
        {content?.items.flatMap((i) => (i.type === 'problem' && !i.problem.resolved ? [
          <div key={i.key} className="peek-note warn"><TriangleAlert aria-hidden /> {i.problem.message}</div>,
        ] : []))}
        {events.length === 0 && <p className="muted">Nothing planned.</p>}
        {events.map((o) => <PeekEvent key={o.id} occ={o} onOpen={() => open(o)} />)}
      </div>
    </Sheet>
  );
}

function PeekEvent({ occ, onOpen }: { occ: Occ; onOpen: () => void }) {
  const color = useEventColor(occ);
  const skipped = useSkipped(occ);
  return (
    <button className={`peek-ev ${skipped ? 'skipped' : ''}`} style={color ? { ['--c' as string]: color } : undefined} onClick={onOpen}>
      <span className="peek-time">{occ.allDay ? range(occ.start, occ.end, true) : range(occ.start, occ.end)}</span>
      <span className="peek-title">{occ.title}</span>
      {occ.locationName && <span className="peek-loc muted">{occ.locationName}</span>}
      <MemberChips ids={occ.members} />
    </button>
  );
}
