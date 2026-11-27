import { Clock, TreePalm } from 'lucide-react';
import type { Holiday } from '../../api';
import { useApp } from '../../state';
import { clockLabel, dayLabel, parse } from '../../time';
import { MemberChips } from '../Chips';
import './HolidayBand.css';

/** A holiday on a day: who's off and which adults aren't. */
export function HolidayBand({ holiday: h, onEdit }: { holiday: Holiday; onEdit?: () => void }) {
  const app = useApp();
  const family = app.boot.members.filter((m) => m.role === 'adult' || m.role === 'child');
  const off = family.filter((m) => h.off.includes(m.id));
  const notOff = family.filter((m) => m.role === 'adult' && !h.off.includes(m.id));
  const multi = h.start !== h.end;
  // Part of a day (PTO): labelled simply "Off", with who and when.
  if (h.startTime && h.endTime) {
    return (
      <div className="holiday-band part-day" onClick={onEdit} title={onEdit ? 'Edit time off' : undefined}>
        <span className="holiday-name"><Clock aria-hidden /> Off<span className="muted"> · {clockLabel(h.startTime)} – {clockLabel(h.endTime)}</span></span>
        <span className="holiday-who">{off.length > 0 ? <MemberChips ids={off.map((m) => m.id)} /> : <span className="muted">nobody</span>}</span>
      </div>
    );
  }
  return (
    <div className="holiday-band" onClick={onEdit} title={onEdit ? "Edit who's off" : undefined}>
      <span className="holiday-name"><TreePalm aria-hidden /> {h.name}{multi && <span className="muted"> · {dayLabel(parse(h.start))} – {dayLabel(parse(h.end))}</span>}{h.startTime && h.endTime && <span className="muted"> · {clockLabel(h.startTime)} – {clockLabel(h.endTime)}</span>}</span>
      <span className="holiday-who">
        {off.length > 0 ? <>off: <MemberChips ids={off.map((m) => m.id)} /></> : <span className="muted">nobody off</span>}
        {notOff.length > 0 && <span className="muted"> · not off: {notOff.map((m) => m.name).join(', ')}</span>}
      </span>
    </div>
  );
}
