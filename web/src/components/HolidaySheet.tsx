import { useState } from 'react';
import { api, type Holiday } from '../api';
import { errorText, useApp } from '../state';
import { MemberPicker } from './Chips';

/**
 * Add or edit a holiday / day off. Everyone in the family starts ticked as off; untick anyone who isn't
 * (e.g. a parent who still works). Kids who are off skip school and other repeating supervised events;
 * adults who are off have no work hours that day.
 */
export function HolidaySheet({ holiday, onClose }: { holiday: Partial<Holiday>; onClose: () => void }) {
  const app = useApp();
  const family = app.boot.members.filter((m) => m.role !== 'caregiver');
  const kids = family.filter((m) => m.role === 'child').map((m) => m.id);
  const adults = family.filter((m) => m.role === 'adult').map((m) => m.id);
  const [name, setName] = useState(holiday.name ?? '');
  const [start, setStart] = useState(holiday.start ?? '');
  const [end, setEnd] = useState(holiday.end ?? holiday.start ?? '');
  const [off, setOff] = useState<string[]>(holiday.off ?? family.map((m) => m.id));
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [confirmDelete, setConfirmDelete] = useState(false);
  const isNew = !holiday.id;

  const save = async (e: React.FormEvent) => {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      await api.saveHoliday({ id: holiday.id ?? '', name, start, end: end || start, off });
      onClose();
    } catch (err) {
      setError(errorText(err));
      setBusy(false);
    }
  };

  const remove = async () => {
    setBusy(true);
    try {
      await api.deleteHoliday(holiday.id!);
      onClose();
    } catch (err) {
      setError(errorText(err));
      setBusy(false);
    }
  };

  const offKids = kids.filter((k) => off.includes(k));
  const working = adults.filter((a) => !off.includes(a));
  const summary = [
    offKids.length ? `${names(app, offKids)} skip school and other repeating supervised events.` : 'No kids are off: school runs as normal.',
    working.length ? `${names(app, working)} still work${working.length === 1 ? 's' : ''} as usual.` : 'No one works that day.',
  ];

  return (
    <div className="sheet-backdrop" onClick={onClose}>
      <form className="sheet" onClick={(e) => e.stopPropagation()} onSubmit={save}>
        <header className="sheet-head">
          <h2>{isNew ? 'New holiday / day off' : 'Holiday / day off'}</h2>
          <button type="button" className="btn ghost" onClick={onClose} aria-label="Close">✕</button>
        </header>
        <div className="sheet-body">
          <input className="title-input" autoFocus={isNew && !name} placeholder="Name, e.g. Thanksgiving or Teacher work day" value={name} onChange={(e) => setName(e.target.value)} required />
          <div className="row wrap">
            <label>First day<input type="date" value={start} onChange={(e) => { const d = e.target.value; setStart(d); if (!end || end < d) setEnd(d); }} required /></label>
            <label>Last day<input type="date" value={end} min={start} onChange={(e) => setEnd(e.target.value)} /></label>
          </div>

          <label className="field-label">Who's off</label>
          <MemberPicker members={family} value={off} onChange={setOff} />
          <div className="row wrap quick-off">
            <button type="button" className="link small" onClick={() => setOff(family.map((m) => m.id))}>Everyone</button>
            <button type="button" className="link small" onClick={() => setOff(kids)}>Just the kids</button>
            <button type="button" className="link small" onClick={() => setOff(adults)}>Just the adults</button>
          </div>
          <ul className="holiday-effects">{summary.map((s) => <li key={s}>{s}</li>)}</ul>
          <p className="muted small">One-off events that day (a party, a match) still happen. Childcare and ride problems update to match.</p>
          {error && <div className="error">{error}</div>}
        </div>
        <footer className="sheet-foot">
          {!isNew && (confirmDelete
            ? <><span className="muted">Remove this holiday?</span>
              <button type="button" className="btn danger" disabled={busy} onClick={() => void remove()}>Remove</button>
              <button type="button" className="btn ghost" onClick={() => setConfirmDelete(false)}>Keep</button></>
            : <button type="button" className="btn ghost danger-text" onClick={() => setConfirmDelete(true)}>Remove…</button>)}
          <span className="spacer" />
          <button type="button" className="btn ghost" onClick={onClose}>Cancel</button>
          <button className="btn primary" disabled={busy}>Save</button>
        </footer>
      </form>
    </div>
  );
}

function names(app: ReturnType<typeof useApp>, ids: string[]): string {
  const list = ids.map((id) => app.member(id)?.name ?? id);
  return list.length <= 2 ? list.join(' and ') : `${list.slice(0, -1).join(', ')} and ${list[list.length - 1]}`;
}
