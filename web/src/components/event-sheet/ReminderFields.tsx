import { Bell, X } from 'lucide-react';
import { useState } from 'react';
import { useApp } from '../../state';
import { reminderChoices, reminderLabel } from '../../reminders';
import type { Form, SetField } from './eventForm';
import './ReminderFields.css';

const MAX = 5;

/**
 * "Remind me": notifications before the event, to the phones of the people in it (every adult for a kids-only
 * event). Stored as minutes before the start; the choices follow the event's start time and all-day setting.
 */
export function ReminderFields({ form, set }: { form: Form; set: SetField }) {
  const app = useApp();
  const [open, setOpen] = useState(form.remindMinutes.length > 0);
  const startMin = form.allDay ? 0 : toMinutes(form.startTime);
  const label = (m: number) => reminderLabel(m, startMin, form.allDay);
  const choices = reminderChoices(startMin, form.allDay).filter((m) => !form.remindMinutes.includes(m));
  const add = (m: number) => set('remindMinutes', [...form.remindMinutes, m].sort((a, b) => b - a));
  const remove = (m: number) => set('remindMinutes', form.remindMinutes.filter((x) => x !== m));

  if (!open) {
    if (app.readOnly) return null;
    return <button type="button" className="link reminders-open" onClick={() => setOpen(true)}><Bell aria-hidden /> Remind me</button>;
  }

  return (
    <div className="reminders">
      <label className="field-label"><Bell aria-hidden /> Reminders</label>
      <div className="reminder-list">
        {form.remindMinutes.map((m) => (
          <span key={m} className="reminder-chip">
            {label(m)}
            {!app.readOnly && <button type="button" className="link" aria-label={`Remove the reminder ${label(m)}`} onClick={() => remove(m)}><X aria-hidden /></button>}
          </span>
        ))}
        {!app.readOnly && form.remindMinutes.length < MAX && choices.length > 0 && (
          <select className="reminder-add" value="" aria-label="Add a reminder" onChange={(e) => { if (e.target.value !== '') add(Number(e.target.value)); }}>
            <option value="">{form.remindMinutes.length ? 'Add another…' : 'Choose when…'}</option>
            {choices.map((m) => <option key={m} value={m}>{label(m)}</option>)}
          </select>
        )}
      </div>
      <p className="muted small">
        A notification goes to the phones of the people in this event{' '}
        (to the grown-ups when it's just the kids), if they've turned on notifications in Settings → Account.
      </p>
    </div>
  );
}

const toMinutes = (hhmm: string) => {
  const [h, m] = hhmm.split(':').map(Number);
  return (h || 0) * 60 + (m || 0);
};
