import { useState } from 'react';
import { api, type Holiday } from '../api';
import { errorText, useApp } from '../state';
import { MemberPicker } from './Chips';
import { ConfirmDelete, Sheet } from './Sheet';
import './HolidaySheet.css';

/**
 * Add or edit a holiday / day off. Everyone in the family starts ticked as off; untick anyone who isn't
 * (e.g. a parent who still works). Kids who are off skip school and other repeating supervised events;
 * adults who are off have no work hours and skip their repeating work meetings that day. "Part of the day" turns it
 * into a few hours off (e.g. two hours of PTO to cover childcare): only that window is taken out of the day.
 */
export function HolidaySheet({ holiday, onClose }: { holiday: Partial<Holiday>; onClose: () => void }) {
  const app = useApp();
  const family = app.boot.members.filter((m) => m.role === 'adult' || m.role === 'child');
  const kids = family.filter((m) => m.role === 'child').map((m) => m.id);
  const adults = family.filter((m) => m.role === 'adult').map((m) => m.id);
  const [name, setName] = useState(holiday.name ?? '');
  const [start, setStart] = useState(holiday.start ?? '');
  const [end, setEnd] = useState(holiday.end ?? holiday.start ?? '');
  const [off, setOff] = useState<string[]>(holiday.off ?? family.map((m) => m.id));
  const [partial, setPartial] = useState(!!(holiday.startTime && holiday.endTime));
  const [startTime, setStartTime] = useState(holiday.startTime?.slice(0, 5) ?? '15:00');
  const [endTime, setEndTime] = useState(holiday.endTime?.slice(0, 5) ?? '17:00');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [confirmDelete, setConfirmDelete] = useState(false);
  const isNew = !holiday.id;

  const save = async (e: React.FormEvent) => {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const times = partial ? { startTime: `${startTime}:00`, endTime: `${endTime}:00` } : { startTime: null, endTime: null };
      await api.saveHoliday({ id: holiday.id ?? '', name: partial ? 'Off' : name, start, end: partial ? start : end || start, off, ...times });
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
  const offAdults = adults.filter((a) => off.includes(a));
  const notOff = adults.filter((a) => !off.includes(a));
  const then = partial ? ' then' : '';
  const summary = [
    offKids.length ? `${names(app, offKids)} skip school and other repeating supervised events${then}.` : 'No kids are off: school runs as normal.',
    offAdults.length ? `${names(app, offAdults)} skip work hours and repeating work meetings${then}.` : 'No adults are off.',
    ...(notOff.length ? [`Not off: ${names(app, notOff)}. Their day carries on as usual.`] : []),
  ];

  return (
    <Sheet title={partial ? (isNew ? 'New time off' : 'Time off') : isNew ? 'New holiday / day off' : 'Holiday / day off'} onClose={onClose} onSubmit={save} footer={<>
      {!isNew && <ConfirmDelete confirming={confirmDelete} onConfirming={setConfirmDelete} question={partial ? 'Remove this time off?' : 'Remove this holiday?'} label="Remove" busy={busy} onDelete={() => void remove()} />}
      <span className="spacer" />
      <button type="button" className="btn ghost" onClick={onClose}>Cancel</button>
      <button className="btn primary" disabled={busy}>Save</button>
    </>}>
      {/* Part of a day is labelled simply "Off": no name to give. */}
      {!partial && <input className="title-input" autoFocus={isNew && !name} placeholder="Name, e.g. Thanksgiving or Teacher work day" value={name} onChange={(e) => setName(e.target.value)} required />}
      <div className="row wrap">
        <label>First day<input type="date" value={start} onChange={(e) => { const d = e.target.value; setStart(d); if (!end || end < d) setEnd(d); }} required /></label>
        {!partial && <label>Last day<input type="date" value={end} min={start} onChange={(e) => setEnd(e.target.value)} /></label>}
        {partial && <>
          <label>From<input type="time" value={startTime} onChange={(e) => setStartTime(e.target.value)} required /></label>
          <label>To<input type="time" value={endTime} min={startTime} onChange={(e) => setEndTime(e.target.value)} required /></label>
        </>}
      </div>
      <label className="check"><input type="checkbox" checked={partial} onChange={(e) => { setPartial(e.target.checked); if (e.target.checked) setEnd(start); else if (name === 'Off') setName(''); }} /> Part of the day only (a few hours off)</label>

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
    </Sheet>
  );
}

function names(app: ReturnType<typeof useApp>, ids: string[]): string {
  const list = ids.map((id) => app.member(id)?.name ?? id);
  return list.length <= 2 ? list.join(' and ') : `${list.slice(0, -1).join(', ')} and ${list[list.length - 1]}`;
}
