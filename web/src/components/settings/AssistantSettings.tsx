import { useState } from 'react';
import { api } from '../../api';
import { setApiKey, useApiKey } from '../../assistant/apiKey';
import { MODEL } from '../../assistant/apiChat';
import { formatCost, resetTotalCost, useTotalCost } from '../../assistant/apiCost';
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
      <ApiKeyField />
      {error && <div className="error">{error}</div>}
      <div className="row">
        <button className="btn primary">Save</button>
        <button type="button" className="btn ghost" onClick={() => api.restartAssistant().then(() => app.toast('Assistant restarted')).catch((e) => app.toast(errorText(e), 'error'))}>Restart assistant</button>
        {saved && <span className="ok-line">Saved</span>}
      </div>
    </form>
  );
}

/** TESTING ONLY: an Anthropic API key in this browser's localStorage switches the assistant to the API. */
function ApiKeyField() {
  const stored = useApiKey();
  const total = useTotalCost();
  const [draft, setDraft] = useState('');
  return (
    <fieldset>
      <legend>Claude API key (testing)</legend>
      <p className="muted small">
        With a key here, this browser's assistant talks to the Claude API directly ({MODEL}) instead of the Claude Code
        session above. The key is kept in this browser's local storage only, in plain text, so use a temporary key and clear it when you're done.
      </p>
      {stored ? (
        <div className="row">
          <span className="muted">Key set: {stored.slice(0, 10)}…{stored.slice(-4)}</span>
          <button type="button" className="btn ghost" onClick={() => setApiKey(null)}>Clear key</button>
        </div>
      ) : (
        <div className="row">
          <input type="password" autoComplete="off" placeholder="sk-ant-…" value={draft} onChange={(e) => setDraft(e.target.value)} aria-label="Claude API key" />
          <button type="button" className="btn" disabled={!draft.trim()} onClick={() => { setApiKey(draft); setDraft(''); }}>Use key</button>
        </div>
      )}
      <div className="row">
        <span className="muted">Spent in this browser (estimate): {formatCost(total)}</span>
        <button type="button" className="btn ghost" disabled={total === 0} onClick={resetTotalCost}>Reset</button>
      </div>
    </fieldset>
  );
}
