import { Cake, ChevronLeft, ChevronRight, List, Plus, Settings, TriangleAlert } from 'lucide-react';
import { useEffect, useMemo, useRef, useState, type TouchEvent } from 'react';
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
// When the grid is drawn turned a quarter, kept in step with MonthView.css.
const ROTATED = '(orientation: portrait) and (pointer: coarse) and (max-width: 600px)';
const HEAD = 23;

// Four weeks at a time, starting with this week.
const WEEKS = 4;
// Weeks run Sunday to Saturday here, like a wall calendar.
const sundayOf = (d: Date) => addDays(startOfDay(d), -d.getDay());
const weekdays = [dayNames[6], ...dayNames.slice(0, 6)];
const shortMonth = (d: Date) => d.toLocaleString('en', { month: 'short' });

/** "Nov 23 – Jan 3, 2027": the span the grid shows. */
function spanLabel(from: Date, last: Date): string {
  const a = `${shortMonth(from)} ${from.getDate()}`;
  const b = `${shortMonth(last)} ${last.getDate()}`;
  return from.getFullYear() === last.getFullYear() ? `${a} – ${b}, ${last.getFullYear()}` : `${a}, ${from.getFullYear()} – ${b}, ${last.getFullYear()}`;
}

/** The events shown on a day: the real ones, not the assistant's proposals. */
const eventsOf = (c: DayContent | undefined): Occ[] =>
  c ? c.items.flatMap((i) => (i.type === 'event' && !i.ghost ? [i.occ] : [])) : [];

/** Four weeks as a grid, from this week's Sunday, filling the screen. Tapping a day lists it in full. */
export function MonthView({ onAgenda }: { onAgenda: () => void }) {
  const app = useApp();
  const today = useMemo(() => startOfDay(parse(app.boot.now)), [app.boot.now]);
  const thisWeek = useMemo(() => sundayOf(today), [today]);
  // Pages of four weeks from this week: 0 is now, 1 the four after, -1 the four before.
  const [page, setPage] = useState(0);
  const [peek, setPeek] = useState<string | null>(null);

  const weeks = WEEKS;
  const { from, to } = useMemo(() => {
    const from = addDays(thisWeek, page * WEEKS * 7);
    return { from, to: addDays(from, WEEKS * 7) };
  }, [thisWeek, page]);
  const { data } = useAgendaData(from, to);
  const index = useMemo(() => indexAgenda(data, { from, to, filter: [], freeSlots: [], member: app.member }), [data, from, to, app.member]);

  // How many event lines fit in a cell, from the grid's measured height.
  const grid = useRef<HTMLDivElement>(null);
  const [lines, setLines] = useState(2);
  useEffect(() => {
    const el = grid.current;
    if (!el) return;
    const ro = new ResizeObserver(() => setLines(Math.max(1, Math.floor((el.clientHeight / weeks - HEAD - 2) / LINE))));
    ro.observe(el);
    return () => ro.disconnect();
  }, [weeks]);

  // Swipe sideways for the next or previous four weeks.
  const touch = useRef<{ x: number; y: number } | null>(null);
  const onTouchStart = (e: TouchEvent) => { touch.current = { x: e.touches[0].clientX, y: e.touches[0].clientY }; };
  const onTouchEnd = (e: TouchEvent) => {
    const t = touch.current;
    touch.current = null;
    if (!t) return;
    let dx = e.changedTouches[0].clientX - t.x;
    let dy = e.changedTouches[0].clientY - t.y;
    // Drawn sideways on an upright phone (MonthView.css): the grid's left-to-right runs down the screen.
    if (window.matchMedia(ROTATED).matches) [dx, dy] = [dy, -dx];
    if (Math.abs(dx) > 60 && Math.abs(dx) > Math.abs(dy) * 1.5) setPage((p) => p + (dx < 0 ? 1 : -1));
  };

  const todayKey = dateKey(today);
  const cells: Date[] = [];
  for (let d = from; d < to; d = addDays(d, 1)) cells.push(d);

  return (
    <div className="month" onTouchStart={onTouchStart} onTouchEnd={onTouchEnd}>
      <header className="month-bar">
        <button className="btn ghost month-nav" onClick={() => setPage((p) => p - 1)} aria-label="Previous four weeks"><ChevronLeft aria-hidden /></button>
        <h1 className="month-title">{spanLabel(from, addDays(to, -1))}</h1>
        <button className="btn ghost month-nav" onClick={() => setPage((p) => p + 1)} aria-label="Next four weeks"><ChevronRight aria-hidden /></button>
        <span className="spacer" />
        {page !== 0 && <button className="btn small" onClick={() => setPage(0)}>Today</button>}
        {!app.readOnly && (
          <button className="btn small primary" onClick={() => app.openSheet({ mode: 'new', draft: { start: `${todayKey}T09:00:00` } })}>
            <Plus aria-hidden /><span className="lbl"> Event</span>
          </button>
        )}
        <button className="btn small" onClick={onAgenda} title="Back to the agenda"><List aria-hidden /><span className="lbl"> Agenda</span></button>
        <button className="btn ghost month-nav" onClick={() => app.openSettings()} aria-label="Settings"><Settings aria-hidden /></button>
      </header>
      <div className="month-grid" ref={grid} style={{ gridTemplateRows: `repeat(${weeks}, minmax(0, 1fr))` }}>
        {cells.map((day, i) => {
          const key = dateKey(day);
          const content = index.days.get(key);
          const events = eventsOf(content);
          const holiday = content?.holidays[0];
          const room = lines - (holiday ? 1 : 0);
          const shown = events.length > room ? events.slice(0, Math.max(0, room - 1)) : events;
          const more = events.length - shown.length;
          const cls = ['m-day', day.getDate() === 1 ? 'first' : '', key === todayKey ? 'today' : '', day < today ? 'past' : '',
            holiday ? 'holiday' : '', day.getDay() === 0 || day.getDay() === 6 ? 'weekend' : ''].join(' ');
          return (
            <button key={key} className={cls} onClick={() => setPeek(key)} aria-label={longDayLabel(day)}>
              <span className="m-head">
                {i < 7 && <span className="m-wd">{weekdays[i].abbr}</span>}
                <span className="m-num">{day.getDate() === 1 || day.getTime() === from.getTime() ? `${shortMonth(day)} ${day.getDate()}` : day.getDate()}</span>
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
