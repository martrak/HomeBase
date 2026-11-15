import { api } from '../../api';
import { errorText, useApp } from '../../state';
import { useSettingsForm } from './useSettingsForm';

const trustLabels: Record<string, string> = {
  event_notes: "Adding or editing an event's notes",
  event_important: 'Marking events important (or not)',
};

export function AssistantSettings() {
  const app = useApp();
  const { s, setS, save, saved, error } = useSettingsForm();
  const toggleTrust = (k: string) => setS((x) => ({ ...x, trustedActions: x.trustedActions.includes(k) ? x.trustedActions.filter((a) => a !== k) : [...x.trustedActions, k] }));
  return (
    <form className="card-form" onSubmit={(e) => { e.preventDefault(); void save(s); }}>
      <fieldset>
        <legend>Let Claude do these without review</legend>
        <p className="muted small">Everything else (new events, moves, deletes, care plans, people, places) always waits for you. Auto-accepted changes show in History with Undo.</p>
        {app.boot.trustable.map((k) => (
          <label key={k} className="check"><input type="checkbox" checked={s.trustedActions.includes(k)} onChange={() => toggleTrust(k)} /> {trustLabels[k] ?? k}</label>
        ))}
      </fieldset>
      <label>Proposals expire after (days, also when their event starts)<input type="number" min={1} value={s.proposalExpiryDays} onChange={(e) => setS({ ...s, proposalExpiryDays: Number(e.target.value) })} /></label>
      <label className="check"><input type="checkbox" checked={s.assistantAutoStart} onChange={(e) => setS({ ...s, assistantAutoStart: e.target.checked })} /> Start Claude when Homebase starts</label>
      <label>Model (optional, e.g. sonnet or opus)<input value={s.assistantModel ?? ''} onChange={(e) => setS({ ...s, assistantModel: e.target.value || null })} /></label>
      {error && <div className="error">{error}</div>}
      <div className="row">
        <button className="btn primary">Save</button>
        <button type="button" className="btn ghost" onClick={() => api.restartAssistant().then(() => app.toast('Assistant restarted')).catch((e) => app.toast(errorText(e), 'error'))}>Restart assistant</button>
        {saved && <span className="ok-line">Saved</span>}
      </div>
    </form>
  );
}
