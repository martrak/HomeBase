import { useEffect, useState } from 'react';
import { api, type Settings } from '../../api';
import { TimeInput } from '../TimeInput';
import { useSettingsForm } from './useSettingsForm';

export function HouseholdSettings() {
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
