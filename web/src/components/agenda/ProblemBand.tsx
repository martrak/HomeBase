import { Check, ChevronDown, ChevronUp } from 'lucide-react';
import { useState } from 'react';
import { api, type Problem } from '../../api';
import { isGap, kindLabel, problemPrompt } from '../../problems';
import { errorText, useApp } from '../../state';
import { dateKey, dayLabel, parse, timeStr } from '../../time';
import './ProblemBand.css';

/**
 * A care gap, ride gap or conflict: one line, with what can be done about it behind Options.
 * `inChat` leaves out "Ask Claude" (the band is already inside a conversation with Claude).
 */
export function ProblemBand({ problem: p, recurring, inChat = false }: { problem: Problem; recurring: boolean; inChat?: boolean }) {
  const app = useApp();
  const [noting, setNoting] = useState(false);
  const [note, setNote] = useState('');
  const [everyTime, setEveryTime] = useState(recurring);
  const [menu, setMenu] = useState(false);
  const when = `${timeStr(parse(p.start))}–${timeStr(parse(p.end))}`;
  const multiDay = dateKey(parse(p.start)) !== dateKey(parse(p.end)) && !(parse(p.end).getHours() === 0 && parse(p.end).getMinutes() === 0);
  if (p.resolved) {
    return (
      <div className="band resolved">
        <Check aria-hidden /> {p.kind === 'care_gap' ? `Gap accepted (${when})` : `${kindLabel[p.kind]} marked fine`}: {p.resolutionNote}
        {p.acceptedGapId && <button className="link" onClick={() => api.reopenGap(p.acceptedGapId!).catch((e) => app.toast(errorText(e), 'error'))}>Reopen</button>}
        {p.acceptedProblemId && <button className="link" onClick={() => api.reopenProblem(p.acceptedProblemId!).catch((e) => app.toast(errorText(e), 'error'))}>Reopen</button>}
      </div>
    );
  }
  const canMarkFine = p.kind !== 'care_gap' && (p.eventIds?.length ?? 0) > 0;
  const carers = p.caregivers ?? [];
  const accept = async () => {
    try {
      if (p.kind === 'care_gap') await api.acceptGap({ children: p.children, start: p.start, end: p.end, note });
      else await api.acceptProblem({ kind: p.kind, eventIds: p.eventIds ?? [], leg: p.leg, date: everyTime ? null : p.start.slice(0, 10), note });
      setNoting(false);
    } catch (e) { app.toast(errorText(e), 'error'); }
  };
  const freeCarers = carers.filter((c) => c.free);
  const close = () => setMenu(false);
  return (
    <div className={`band ${isGap(p) ? 'gap' : 'conflict'} ${menu || noting ? 'open' : ''}`}>
      <div className="band-row">
        <div className="band-text">
          <b>{kindLabel[p.kind]}</b> · {p.message}{multiDay ? ` (${dayLabel(parse(p.start))} ${timeStr(parse(p.start))} – ${dayLabel(parse(p.end))} ${timeStr(parse(p.end))})` : ''}
          {!menu && freeCarers.length > 0 && <span className="band-hint"> · {freeCarers.map((c) => app.member(c.id)?.name ?? c.id).join(', ')} free</span>}
        </div>
        {!noting && !app.readOnly && (
          <button className="btn small band-options" aria-expanded={menu} onClick={() => setMenu((m) => !m)}>
            Options {menu ? <ChevronUp aria-hidden /> : <ChevronDown aria-hidden />}
          </button>
        )}
      </div>
      {menu && (
        <div className="band-menu" role="menu">
          {p.kind === 'care_gap' && carers.length > 0 && (
            <div className="band-carers">
              {carers.map((c) => (
                <span key={c.id} className={`carer ${c.free ? 'free' : 'busy'}`}>
                  {app.member(c.id)?.name ?? c.id} {c.free ? 'is free' : `busy${c.busyWith && c.busyWith !== 'busy' ? ` (${c.busyWith})` : ''}`}
                </span>
              ))}
            </div>
          )}
          {freeCarers.map((c) => (
            <button key={c.id} role="menuitem" className="menu-item primary" onClick={() => { close(); app.planCare(p, c.id); }}>
              Book {app.member(c.id)?.name ?? c.id}<span className="muted"> · care event for this gap</span>
            </button>
          ))}
          {p.kind === 'care_gap' && (
            <button role="menuitem" className="menu-item" onClick={() => { close(); app.planCare(p); }}>Plan care…<span className="muted"> · pick who covers it</span></button>
          )}
          {!inChat && (
            <button role="menuitem" className="menu-item" onClick={() => { close(); void app.askClaude(problemPrompt(p)); }}>Ask Claude<span className="muted"> · get options and proposals</span></button>
          )}
          {(p.kind === 'care_gap' || canMarkFine) && (
            <button role="menuitem" className="menu-item" onClick={() => { close(); setNoting(true); }}>It's fine…<span className="muted"> · mark it OK with a note</span></button>
          )}
        </div>
      )}
      {noting && (
        <form className="band-note" onSubmit={(e) => { e.preventDefault(); void accept(); }}>
          <input autoFocus value={note} onChange={(e) => setNote(e.target.value)}
            placeholder={p.kind === 'care_gap' ? 'Why is it fine? e.g. Mia is home by 3:30 and Anna is back at 4' : 'Why is it fine? e.g. Kristen does the pickup with Benjamin along'} />
          {canMarkFine && recurring && (
            <span className="scope-pick">
              <label className="check"><input type="radio" checked={everyTime} onChange={() => setEveryTime(true)} /> Every time</label>
              <label className="check"><input type="radio" checked={!everyTime} onChange={() => setEveryTime(false)} /> Just this day</label>
            </span>
          )}
          <button className="btn small" disabled={!note.trim()}>{p.kind === 'care_gap' ? 'Accept gap' : 'Mark fine'}</button>
          <button type="button" className="btn small ghost" onClick={() => setNoting(false)}>Cancel</button>
        </form>
      )}
    </div>
  );
}
