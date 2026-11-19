import { CalendarDays } from 'lucide-react';
import { dayLabel, parse, relativeDays } from '../../time';
import type { Suggestion } from './useHolidaySuggestions';
import './HolidayPrompt.css';

/** "Coming up: who's off?" for holidays in the next few weeks nobody has set up. */
export function HolidayPrompt({ items, today, onJump, onSetUp, onDismiss }: {
  items: Suggestion[];
  today: Date;
  onJump: (date: string) => void;
  onSetUp: (s: Suggestion) => void;
  onDismiss: (date: string) => void;
}) {
  if (items.length === 0) return null;
  return (
    <div className="holiday-prompt" role="status">
      <div className="hp-title"><CalendarDays aria-hidden /> Coming up: who's off?</div>
      {items.map((s) => {
        const d = parse(s.date);
        const days = Math.round((d.getTime() - today.getTime()) / 86400000);
        return (
          <div key={s.date} className="hp-line">
            <button className="link hp-name" onClick={() => onJump(s.date)}>{s.name}</button>
            <span className="muted">{dayLabel(d)} · {relativeDays(days)}</span>
            <span className="spacer" />
            <button className="btn small primary" onClick={() => onSetUp(s)}>Set up…</button>
            <button className="btn small ghost" onClick={() => onDismiss(s.date)}>Not off</button>
          </div>
        );
      })}
    </div>
  );
}
