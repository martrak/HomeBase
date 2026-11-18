import { useState } from 'react';
import { durationLabel, shortDate } from '../../time';
import { TimeInput } from '../TimeInput';
import {
  endCountsFromStart, endsLabel, formDuration, lengths, withEndTime, withLength, withStartDate, withStartTime,
  type Form, type SetField, type UpdateForm,
} from './eventForm';
import './WhenFields.css';

/** All day, start and end, and quick length chips. Moving the start keeps the event's length. */
export function WhenFields({ form, set, update }: { form: Form; set: SetField; update: UpdateForm }) {
  const [showEndDate, setShowEndDate] = useState(false);
  const duration = formDuration(form);
  const multiDay = form.endDate !== form.date;
  return (
    <>
      <div className="row">
        <label className="check"><input type="checkbox" checked={form.allDay} onChange={(e) => set('allDay', e.target.checked)} /> All day</label>
      </div>
      {form.allDay && (
        <div className="row wrap" role="radiogroup" aria-label="Are they around that day?">
          <label className="check"><input type="radio" name="busy" required checked={form.busy === true} onChange={() => set('busy', true)} /> Away or busy all day</label>
          <label className="check"><input type="radio" name="busy" required checked={form.busy === false} onChange={() => set('busy', false)} /> Just a reminder (they're around)</label>
        </div>
      )}
      <div className="row wrap">
        <label>Starts<input type="date" value={form.date} onChange={(e) => { const d = e.target.value; if (d) update((f) => withStartDate(f, d)); }} required /></label>
        {!form.allDay && (
          <label>From<TimeInput aria-label="Start time" value={form.startTime} required onChange={(v) => update((f) => withStartTime(f, v))} /></label>
        )}
        {!form.allDay && (
          <label>To<TimeInput aria-label="End time" value={form.endTime} required from={endCountsFromStart(form) ? form.startTime : undefined}
            onChange={(v) => update((f) => withEndTime(f, v))} /></label>
        )}
        {(form.allDay || showEndDate || multiDay) && (
          <label>{form.allDay ? 'Ends' : 'End date'}<input type="date" value={form.endDate} min={form.date} onChange={(e) => set('endDate', e.target.value)} /></label>
        )}
      </div>
      {duration !== null && (
        <div className="row wrap length-row">
          <span className="length-label">Length</span>
          {lengths.map((l) => (
            <button type="button" key={l.mins} className={`pick small ${duration === l.mins ? 'on' : ''}`} onClick={() => update((f) => withLength(f, l.mins))}>{l.label}</button>
          ))}
          {!lengths.some((l) => l.mins === duration) && (
            <span className={`duration ${duration <= 0 ? 'bad' : ''}`}>{duration <= 0 ? 'ends before it starts' : durationLabel(duration)}</span>
          )}
          {multiDay && duration > 0 && <span className="tag">{endsLabel(form, shortDate)}</span>}
          {!showEndDate && !multiDay && (
            <button type="button" className="link small" onClick={() => setShowEndDate(true)}>Ends on another day…</button>
          )}
        </div>
      )}
    </>
  );
}
