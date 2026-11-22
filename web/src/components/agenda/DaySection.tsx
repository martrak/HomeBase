import { Cake, CalendarDays, MessageCircle } from 'lucide-react';
import type { Holiday } from '../../api';
import { useApp } from '../../state';
import { dayLabel, longDayLabel, overlapsDay, parse, range, timeStr } from '../../time';
import { EventRow } from './EventRow';
import { HolidayBand } from './HolidayBand';
import { ProblemBand } from './ProblemBand';
import type { DayContent, Separator } from './dayItems';
import { isEmptyDay } from './dayItems';
import type { Highlight } from './useUiCommands';
import './DaySection.css';

const overlaps = (a: { start: string; end: string }, b: { start: string; end: string }) =>
  parse(a.start) < parse(b.end) && parse(a.end) > parse(b.start);

/** One day of the agenda, with its month/week header when it starts one. */
export function DaySection({ day, dayKey, isToday, past, content, separator, suggestion, conflictIds, recurringIds, highlight, freeActive, freeFor, sectionRef, onEditHoliday, onDismissSuggestion }: {
  day: Date;
  dayKey: string;
  isToday: boolean;
  past: boolean;
  content: DayContent;
  separator?: Separator;
  /** A US holiday not yet entered for this day. */
  suggestion?: string;
  conflictIds: Set<string>;
  recurringIds: Set<string>;
  highlight: Highlight;
  /** Free slots are showing (Claude's suggested slots are then marked on them, not drawn separately). */
  freeActive: boolean;
  /** Who free slots are for, e.g. "everyone". */
  freeFor: string;
  sectionRef: (el: HTMLElement | null) => void;
  onEditHoliday: (h: Partial<Holiday>) => void;
  onDismissSuggestion: (date: string) => void;
}) {
  const app = useApp();
  const { items, birthdays, holidays, caregiverBusy } = content;
  const empty = isEmptyDay(content);
  return (
    <section ref={sectionRef} className={`day ${isToday ? 'today' : ''} ${empty ? 'empty' : ''} ${past ? 'past' : ''}`}>
      {separator && <div className={`sep ${separator.kind}`}>{separator.label}</div>}
      <h3 className="day-head" onClick={app.readOnly ? undefined : () => app.openSheet({ mode: 'new', draft: { start: `${dayKey}T09:00:00` } })} title={app.readOnly ? undefined : 'Add an event on this day'}>
        <span>{isToday ? `Today · ${longDayLabel(day)}` : dayLabel(day)}</span>
        {!app.readOnly && <button className="day-ask-btn" title="Ask Claude about this day" aria-label={`Ask Claude about ${longDayLabel(day)}`}
          onClick={(e) => { e.stopPropagation(); app.askAboutDay(dayKey); }}><MessageCircle aria-hidden /></button>}
        {birthdays.map((b) => <span key={b.title} className="bday"><Cake aria-hidden /> {b.title}</span>)}
        {empty && !suggestion && <span className="nothing">nothing planned</span>}
        {!app.readOnly && <button className="day-off-btn" title="Add a holiday or day off"
          onClick={(e) => { e.stopPropagation(); onEditHoliday({ start: dayKey, end: dayKey }); }}>+ Day off</button>}
      </h3>
      {holidays.map((h) => <HolidayBand key={h.id} holiday={h} onEdit={app.readOnly ? undefined : () => onEditHoliday(h)} />)}
      {caregiverBusy.length > 0 && (
        <div className="carer-busy">
          <span className="carer-label">Unavailable:</span>
          {caregiverBusy.map((o) => (
            <button key={o.id} className="carer-item" onClick={() => app.openSheet({ mode: 'edit', occurrence: o })} title="Edit">
              {o.members.map((id) => app.member(id)?.name ?? id).join(', ')} {o.allDay ? range(o.start, o.end, true).replace('All day', 'all day') : range(o.start, o.end)}
              {o.title && <span className="muted"> ({o.title})</span>}
            </button>
          ))}
        </div>
      )}
      {suggestion && !app.readOnly && (
        <div className="holiday-suggest">
          <span><CalendarDays aria-hidden /> {suggestion}</span>
          <button className="btn small" onClick={() => onEditHoliday({ name: suggestion, start: dayKey, end: dayKey })}>Add as day off…</button>
          <button className="link small" onClick={() => onDismissSuggestion(dayKey)}>Not off</button>
        </div>
      )}
      {items.map((item) => {
        if (item.type === 'event') return (
          <EventRow key={item.key} occ={item.occ} ghost={item.ghost} removed={item.removed}
            conflict={conflictIds.has(item.occ.id)} highlighted={highlight.ids.has(item.occ.id) || highlight.ids.has(item.occ.eventId)} />
        );
        if (item.type === 'problem') return (
          <ProblemBand key={item.key} problem={item.problem} recurring={item.problem.occurrenceIds.some((id) => recurringIds.has(id))} />
        );
        return (
          <div key={item.key} className={`free ${highlight.slots.some((s) => overlaps(s, item)) ? 'hl' : ''}`}>
            Free {timeStr(parse(item.start))}–{timeStr(parse(item.end))}
            <span className="muted"> · {freeFor}</span>
          </div>
        );
      })}
      {!freeActive && highlight.slots.filter((s) => overlapsDay(s.start, s.end, day)).map((s) => (
        <div key={s.start} className="free hl">Suggested {timeStr(parse(s.start))}–{timeStr(parse(s.end))}</div>
      ))}
    </section>
  );
}
