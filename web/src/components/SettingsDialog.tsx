import { useEffect, useRef, useState } from 'react';
import QRCode from 'qrcode';
import { api, type Settings } from '../api';
import { errorText, useApp } from '../state';
import { PeopleEditor, PlacesEditor } from './People';
import { TimeInput } from './TimeInput';

const tabs: { key: string; label: string }[] = [
  { key: 'household', label: 'Household' },
  { key: 'people', label: 'People' },
  { key: 'places', label: 'Places' },
  { key: 'notes', label: 'Notes' },
  { key: 'assistant', label: 'Assistant' },
  { key: 'phone', label: 'Connect phone' },
];

const trustLabels: Record<string, string> = {
  event_notes: "Adding or editing an event's notes",
  event_important: 'Marking events important (or not)',
};

export function SettingsDialog({ tab, onTab, onClose }: { tab: string; onTab: (t: string) => void; onClose: () => void }) {
  return (
    <div className="sheet-backdrop" onClick={onClose}>
      <div className="dialog" onClick={(e) => e.stopPropagation()}>
        <header className="sheet-head">
          <h2>Settings</h2>
          <button className="btn ghost" onClick={onClose} aria-label="Close">✕</button>
        </header>
        <nav className="tabs">
          {tabs.map((t) => <button key={t.key} className={tab === t.key ? 'on' : ''} onClick={() => onTab(t.key)}>{t.label}</button>)}
        </nav>
        <div className="dialog-body">
          {tab === 'household' && <HouseholdSettings />}
          {tab === 'people' && <PeopleEditor />}
          {tab === 'places' && <PlacesEditor />}
          {tab === 'notes' && <NotesEditor />}
          {tab === 'assistant' && <AssistantSettings />}
          {tab === 'phone' && <ConnectPhone onSettings={() => onTab('household')} />}
        </div>
      </div>
    </div>
  );
}

function useSettingsForm() {
  const app = useApp();
  const [s, setS] = useState<Settings>(app.boot.settings);
  const [saved, setSaved] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const save = async (next: Settings) => {
    setError(null);
    try {
      setS(await api.saveSettings(next));
      setSaved(true);
      window.setTimeout(() => setSaved(false), 1500);
    } catch (e) { setError(errorText(e)); }
  };
  return { s, setS, save, saved, error };
}

function HouseholdSettings() {
  const { s, setS, save, saved, error } = useSettingsForm();
  const [zones, setZones] = useState<{ id: string; name: string }[]>([]);
  useEffect(() => { api.timeZones().then(setZones).catch(() => {}); }, []);
  const set = <K extends keyof Settings>(k: K, v: Settings[K]) => setS((x) => ({ ...x, [k]: v }));
  return (
    <form className="card-form" onSubmit={(e) => { e.preventDefault(); void save(s); }}>
      <label>Household name<input value={s.householdName} onChange={(e) => set('householdName', e.target.value)} /></label>
      <label>Time zone
        <select value={s.timeZone} onChange={(e) => set('timeZone', e.target.value)}>
          {zones.length === 0 && <option value={s.timeZone}>{s.timeZone}</option>}
          {zones.map((z) => <option key={z.id} value={z.id}>{z.name}</option>)}
        </select>
      </label>
      <div className="row wrap">
        <label>Waking hours from<TimeInput value={s.wakingStart.slice(0, 5)} onChange={(v) => set('wakingStart', `${v}:00`)} required /></label>
        <label>to<TimeInput value={s.wakingEnd.slice(0, 5)} onChange={(v) => set('wakingEnd', `${v}:00`)} required /></label>
        <label>Extra minutes per trip<input type="number" min={0} value={s.travelBufferMinutes} onChange={(e) => set('travelBufferMinutes', Number(e.target.value))} /></label>
      </div>
      <label>Working from home, can drive a drop-off or pick-up if the round trip is up to (minutes, 0 = never)
        <input type="number" min={0} step={5} value={s.wfhDriveMinutes ?? 20} onChange={(e) => set('wfhDriveMinutes', Number(e.target.value))} />
      </label>
      <div className="row wrap">
        <label className="grow">Always-important categories<input value={s.importantCategories.join(', ')} onChange={(e) => set('importantCategories', e.target.value.split(',').map((x) => x.trim()).filter(Boolean))} /></label>
        <label>Show important dates (days ahead)<input type="number" min={1} value={s.importantLeadDays} onChange={(e) => set('importantLeadDays', Number(e.target.value))} /></label>
      </div>
      <label className="check"><input type="checkbox" checked={s.allDayIsBusy} onChange={(e) => set('allDayIsBusy', e.target.checked)} /> All-day events count as busy</label>
      <label>Address other devices use (from <code>tailscale serve</code>)<input placeholder="https://family-pc.tail1234.ts.net" value={s.publicUrl ?? ''} onChange={(e) => set('publicUrl', e.target.value || null)} /></label>
      {error && <div className="error">{error}</div>}
      <div className="row"><button className="btn primary">Save</button>{saved && <span className="ok-line">Saved</span>}</div>
    </form>
  );
}

function AssistantSettings() {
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

function NotesEditor() {
  const app = useApp();
  const [text, setText] = useState<string | null>(null);
  const [saved, setSaved] = useState(false);
  useEffect(() => { api.notes().then((n) => setText(n.text)).catch((e) => app.toast(errorText(e), 'error')); }, []); // eslint-disable-line react-hooks/exhaustive-deps
  if (text === null) return <p className="muted">Loading…</p>;
  return (
    <form className="card-form" onSubmit={(e) => { e.preventDefault(); api.saveNotes(text).then(() => { setSaved(true); window.setTimeout(() => setSaved(false), 1500); }).catch((er) => app.toast(errorText(er), 'error')); }}>
      <p className="muted small">Household facts Claude reads at the start of every session ("soccer is always at the north field", "Grandma can't drive after dark"). Claude can suggest additions; you review them.</p>
      <textarea rows={14} value={text} onChange={(e) => setText(e.target.value)} />
      <div className="row"><button className="btn primary">Save notes</button>{saved && <span className="ok-line">Saved</span>}</div>
    </form>
  );
}

function ConnectPhone({ onSettings }: { onSettings: () => void }) {
  const [info, setInfo] = useState<{ local: string; phone?: string | null; hint: string } | null>(null);
  const canvas = useRef<HTMLCanvasElement>(null);
  useEffect(() => { api.pairing().then(setInfo).catch(() => {}); }, []);
  useEffect(() => {
    if (info?.phone && canvas.current) void QRCode.toCanvas(canvas.current, info.phone, { width: 220, margin: 1 });
  }, [info]);
  if (!info) return <p className="muted">Loading…</p>;
  return (
    <div className="card-form">
      {info.phone ? (
        <>
          <p>Scan this with your phone's camera to sign in. It works from anywhere on your tailnet.</p>
          <canvas ref={canvas} className="qr" />
          <p className="muted small break">{info.phone}</p>
          <p className="muted small">Add it to your home screen for an app-like icon. Keep this code private: anyone with it can see and change the calendar.</p>
        </>
      ) : (
        <>
          <p>To use Homebase on a phone, the PC needs to be reachable over HTTPS on your own devices only:</p>
          <ol>
            <li>Install Tailscale on this PC and on the phone, signed in to the same account.</li>
            <li>On this PC run: <code>{info.hint.match(/'(.+?)'/)?.[1] ?? 'tailscale serve --bg 5280'}</code></li>
            <li>Copy the <code>https://….ts.net</code> address it prints into <button className="link" onClick={onSettings}>Household settings</button>, then come back here for the QR code.</li>
          </ol>
        </>
      )}
    </div>
  );
}
