import { describeRule } from '../../recurrence';
import { presets, type Form, type SetField } from './eventForm';

export function RepeatFields({ form, set }: { form: Form; set: SetField }) {
  return (
    <div className="row wrap">
      <label>Repeats
        <select value={form.repeat} onChange={(e) => set('repeat', e.target.value)}>
          {presets.map((p) => <option key={p.key} value={p.key}>{p.label}</option>)}
        </select>
      </label>
      {form.repeat === 'custom' && (
        <label className="grow">Rule<input placeholder="FREQ=WEEKLY;BYDAY=TU,TH" value={form.customRule} onChange={(e) => set('customRule', e.target.value)} />
          {form.customRule.trim() && describeRule(form.customRule.trim()) !== form.customRule.trim() && <span className="muted small">{describeRule(form.customRule.trim())}</span>}
        </label>
      )}
      {form.repeat !== 'none' && form.repeat !== 'custom' && <label>Until<input type="date" value={form.until} onChange={(e) => set('until', e.target.value)} /></label>}
    </div>
  );
}
