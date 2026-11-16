import { useState } from 'react';
import { setApiKey, useApiKey } from '../../assistant/apiKey';
import { MODEL } from '../../assistant/apiChat';
import { formatCost, resetTotalCost, useTotalCost } from '../../assistant/apiCost';
import { useApp } from '../../state';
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
      <ApiKeyField />
      {error && <div className="error">{error}</div>}
      <div className="row">
        <button className="btn primary">Save</button>
        {saved && <span className="ok-line">Saved</span>}
      </div>
    </form>
  );
}

/** The Anthropic API key the assistant uses, kept in this browser's localStorage. */
function ApiKeyField() {
  const stored = useApiKey();
  const total = useTotalCost();
  const [draft, setDraft] = useState('');
  return (
    <fieldset>
      <legend>Claude API key</legend>
      <p className="muted small">
        The assistant talks to the Claude API ({MODEL}) from this browser with this key. It's kept in this browser's
        local storage only, in plain text, so anyone using this browser profile can read it.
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
