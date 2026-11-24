import { ListChecks, Plus, X } from 'lucide-react';
import { useState } from 'react';
import { api, type ChecklistItem, type Occ } from '../../api';
import { errorText, useApp } from '../../state';
import type { Form, SetField } from './eventForm';
import './ChecklistFields.css';

const legs: { leg: ChecklistItem['leg']; label: string; placeholder: string }[] = [
  { leg: 'out', label: 'Before leaving home', placeholder: 'e.g. Goggles' },
  { leg: 'back', label: 'Before leaving there', placeholder: 'e.g. Wet kit bag' },
];

/**
 * The event's checklist: what to bring or do before leaving home and before leaving the place. The list is part of
 * the event (saved with it); ticking is for this occurrence and saves at once, so it doesn't split a repeating event.
 */
export function ChecklistFields({ form, set, occ }: { form: Form; set: SetField; occ?: Occ }) {
  const app = useApp();
  const [open, setOpen] = useState(form.checklist.length > 0);
  const [done, setDone] = useState(() => new Set(occ?.checklist?.filter((c) => c.done).map((c) => c.id) ?? []));
  const [adding, setAdding] = useState<Record<string, string>>({});
  // Only items already saved on this occurrence's event can be ticked.
  const saved = new Set(occ?.checklist?.map((c) => c.id) ?? []);

  const tick = async (id: string, value: boolean) => {
    if (!occ) return;
    const next = new Set(done);
    if (value) next.add(id); else next.delete(id);
    setDone(next);
    try { await api.tickChecklist(occ.id, id, value); }
    catch (e) { setDone(done); app.toast(errorText(e), 'error'); }
  };

  const add = (leg: ChecklistItem['leg']) => {
    const text = (adding[leg] ?? '').trim();
    if (!text) return;
    set('checklist', [...form.checklist, { id: '', text, leg }]);
    setAdding({ ...adding, [leg]: '' });
  };
  const change = (index: number, text: string) => set('checklist', form.checklist.map((x, i) => (i === index ? { ...x, text } : x)));
  const remove = (index: number) => set('checklist', form.checklist.filter((_, i) => i !== index));

  if (!open) {
    return <button type="button" className="link checklist-open" onClick={() => setOpen(true)}><ListChecks aria-hidden /> Add a checklist</button>;
  }

  return (
    <div className="checklist">
      <label className="field-label"><ListChecks aria-hidden /> Checklist</label>
      {legs.map(({ leg, label, placeholder }) => (
        <div key={leg} className="checklist-leg">
          <div className="checklist-leg-title">{label}</div>
          {form.checklist.map((item, i) => item.leg !== leg ? null : (
            <div key={item.id || `new-${i}`} className="checklist-item">
              <input type="checkbox" checked={done.has(item.id)} disabled={app.readOnly || !occ || !saved.has(item.id)}
                title={occ && saved.has(item.id) ? 'Done for this one' : 'Save first to tick it'}
                aria-label={`Done: ${item.text}`} onChange={(e) => void tick(item.id, e.target.checked)} />
              <input className={done.has(item.id) ? 'done' : ''} value={item.text} maxLength={120} readOnly={app.readOnly}
                aria-label="Checklist item" onChange={(e) => change(i, e.target.value)} />
              {!app.readOnly && <button type="button" className="link" aria-label={`Remove ${item.text}`} onClick={() => remove(i)}><X aria-hidden /></button>}
            </div>
          ))}
          {!app.readOnly && (
            <div className="checklist-item add">
              <Plus aria-hidden />
              <input value={adding[leg] ?? ''} placeholder={placeholder} maxLength={120} aria-label={`Add to "${label}"`}
                onChange={(e) => setAdding({ ...adding, [leg]: e.target.value })}
                onKeyDown={(e) => { if (e.key === 'Enter') { e.preventDefault(); add(leg); } }}
                onBlur={() => add(leg)} />
            </div>
          )}
        </div>
      ))}
      <p className="muted small">Ticks are for this {occ?.recurring ? 'occurrence: each time starts fresh' : 'event'}. Leave reminders say how many are left.</p>
    </div>
  );
}
