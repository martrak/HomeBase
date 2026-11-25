import { Bell, Car, CircleHelp, ListChecks, MapPin, Repeat, Sparkles, Star, TriangleAlert } from 'lucide-react';
import { remindersText, startMinutes } from '../../reminders';
import type { Occ } from '../../api';
import { useApp } from '../../state';
import { parse, range, timeStr } from '../../time';
import { MemberChips } from '../Chips';
import './EventRow.css';

export function EventRow({ occ, ghost, removed, conflict, highlighted }: { occ: Occ; ghost?: string; removed?: string; conflict: boolean; highlighted: boolean }) {
  const app = useApp();
  const time = occ.allDay ? range(occ.start, occ.end, true) : range(occ.start, occ.end);
  const off = occ.holidayOff ?? [];
  const kidsGoing = occ.members.filter((m) => app.member(m)?.role === 'child' && !off.includes(m));
  // Everyone it was for is off: show it as not happening (it isn't deleted; it's back once the holiday ends).
  const skipped = off.length > 0 && kidsGoing.length === 0;
  const offTag = occ.offPartDay ? 'off' : 'off for holiday';
  // Events take a light tint of their first member's colour, so whose day it is reads at a glance.
  const tint = !ghost && !removed ? occ.members.map((id) => app.member(id)?.color).find(Boolean) : undefined;
  const cls = ['event', ghost ? 'ghost' : '', removed ? 'removed' : '', skipped ? 'skipped' : '', highlighted ? 'hl' : '', occ.kind === 'care' ? 'care' : '', tint ? 'tinted' : ''].join(' ');
  const open = () => {
    if (ghost || removed) { app.showAssistant(); return; }
    app.openSheet({ mode: 'edit', occurrence: occ });
  };
  // Not happening because of a holiday: just the title, so the day isn't cluttered with what isn't on.
  if (skipped) {
    return (
      <div className={cls} style={tint ? { ['--c' as string]: tint } : undefined} onClick={open} title={occ.offPartDay ? 'Off then. Edit' : 'Off for a holiday. Edit'}>
        <div className="ev-time" />
        <div className="ev-main">
          <div className="ev-title"><span className="ev-title-text">{occ.title}</span><span className="tag off">{offTag}</span></div>
        </div>
      </div>
    );
  }
  return (
    <div className={cls} style={tint ? { ['--c' as string]: tint } : undefined} onClick={open} title={ghost ? 'Proposed by Claude: review it in the assistant pane' : removed ? 'Claude proposed removing this' : 'Edit'}>
      {occ.travelIn > 0 && !occ.allDay && <div className="travel-bar" style={{ ['--t' as string]: `${Math.min(occ.travelIn, 120)}` }} />}
      <div className="ev-time">
        {time}
        {occ.leaveBy && <div className="leave">leave by {timeStr(parse(occ.leaveBy))}</div>}
      </div>
      <div className="ev-main">
        <div className="ev-title">
          {occ.important && <span className="star" title="Important"><Star className="fill" aria-hidden /></span>}
          {occ.title}
          {occ.recurring && <span className="icon" title="Repeats"><Repeat aria-hidden /></span>}
          {occ.supervised && <span className="tag">supervised</span>}
          {occ.kind === 'care' && <span className="tag care">care</span>}
          {occ.kidsAlong && <span className="tag">kids along</span>}
          {occ.allDay && occ.busyEffective && <span className="tag" title="Counts as busy all day: no childcare or driving from them">away all day</span>}
          {conflict && <span className="warn-icon" title="Conflict"><TriangleAlert aria-hidden /></span>}
          {occ.followUp && <span className="tag follow-up" title={`Still to find out: ${occ.followUp}`}><CircleHelp aria-hidden /> needs details</span>}
          {ghost && <span className="tag proposed">proposed</span>}
          {removed && <span className="tag proposed">proposed delete</span>}
          {skipped && <span className="tag off">{offTag}</span>}
          {!skipped && off.length > 0 && <span className="tag off">{off.map((id) => app.member(id)?.name ?? id).join(', ')} off</span>}
        </div>
        <div className="ev-meta">
          <MemberChips ids={occ.members} />
          {occ.locationName && <span className="loc"><MapPin aria-hidden /> {occ.locationName}</span>}
          {occ.travelUnknown && <span className="muted">travel time unknown</span>}
          {(occ.checklist?.length ?? 0) > 0 && (() => {
            const left = occ.checklist!.filter((c) => !c.done);
            return (
              <span className={`muted checklist-count ${left.length === 0 ? 'all-done' : ''}`}
                title={left.length ? `Still to do: ${left.map((c) => c.text).join(', ')}` : 'Checklist done'}>
                <ListChecks aria-hidden /> {occ.checklist!.length - left.length}/{occ.checklist!.length}
              </span>
            );
          })()}
          {(occ.remindMinutes?.length ?? 0) > 0 && (
            <span className="muted reminder-icon" title={`Reminder: ${remindersText(occ.remindMinutes!, startMinutes(occ.start, occ.allDay), occ.allDay)}`}
              aria-label={`Reminder: ${remindersText(occ.remindMinutes!, startMinutes(occ.start, occ.allDay), occ.allDay)}`}><Bell aria-hidden /></span>
          )}
          {(occ.driverOut || occ.driverBack) && (
            <span className="muted"><Car aria-hidden /> {[occ.driverOut, occ.driverBack].filter(Boolean).map((d) => app.member(d!)?.name).filter((v, i, a) => a.indexOf(v) === i).join(' / ')}</span>
          )}
        </div>
      </div>
      {!ghost && !removed && !app.readOnly && (
        <button className="ask-btn" title="Ask Claude about this event" aria-label={`Ask Claude about ${occ.title}`}
          onClick={(e) => { e.stopPropagation(); app.askAbout(occ); }}><Sparkles aria-hidden /> Ask</button>
      )}
    </div>
  );
}
