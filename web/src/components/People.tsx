import { House, MapPin } from 'lucide-react';
import { useState } from 'react';
import { api, type Day, type Member, type Place, type Role, type WorkBlock } from '../api';
import { errorText, useApp } from '../state';
import { dayNames } from '../time';
import { TimeInput } from './TimeInput';
import './People.css';

const roleLabel: Record<Role, string> = { adult: 'Adult', child: 'Child', caregiver: 'Caregiver', friend: 'Friend' };
const weekdays: Day[] = ['monday', 'tuesday', 'wednesday', 'thursday', 'friday'];

function blankMember(palette: string[], used: string[], role: Role = 'adult'): Member {
  return {
    id: '', name: '', aliases: [], role, birthday: null, workHours: [], canStayAlone: false, canDrive: role === 'adult',
    color: palette.find((c) => !used.includes(c)) ?? palette[0],
  };
}

export function MemberForm({ initial, onDone }: { initial: Member; onDone: () => void }) {
  const app = useApp();
  const { palette } = app.boot;
  const [m, setM] = useState<Member>(initial);
  const [aliases, setAliases] = useState(initial.aliases.join(', '));
  const [error, setError] = useState<string | null>(null);
  const set = <K extends keyof Member>(k: K, v: Member[K]) => setM((x) => ({ ...x, [k]: v }));
  const setBlock = (i: number, b: Partial<WorkBlock>) => set('workHours', m.workHours.map((w, j) => (j === i ? { ...w, ...b } : w)));

  const save = async (e: React.FormEvent) => {
    e.preventDefault();
    try {
      await api.saveMember({ ...m, aliases: aliases.split(',').map((a) => a.trim()).filter(Boolean), birthday: m.birthday || null });
      onDone();
    } catch (err) { setError(errorText(err)); }
  };

  return (
    <form className="card-form" onSubmit={save}>
      <div className="row wrap">
        <label className="grow">Name<input autoFocus value={m.name} onChange={(e) => set('name', e.target.value)} required /></label>
        <label>Role
          <select value={m.role} onChange={(e) => set('role', e.target.value as Role)}>
            {(Object.keys(roleLabel) as Role[]).map((r) => <option key={r} value={r}>{roleLabel[r]}</option>)}
          </select>
        </label>
        <label>Birthday<input type="date" value={m.birthday ?? ''} onChange={(e) => set('birthday', e.target.value || null)} /></label>
      </div>
      <label>Other names (used in school emails, texts…)<input placeholder="Mom, M., Mrs Jones" value={aliases} onChange={(e) => setAliases(e.target.value)} /></label>
      <div className="row wrap">
        <div className="swatches">
          {palette.map((c) => <button type="button" key={c} className={`swatch ${m.color === c ? 'on' : ''}`} style={{ background: c }} onClick={() => set('color', c)} aria-label={c} />)}
        </div>
      </div>
      {m.role === 'friend' && <p className="muted small">Not in the household: can be in events, but never covers or drives the kids.</p>}
      <div className="row wrap">
        {(m.role === 'adult' || m.role === 'caregiver') && <label className="check"><input type="checkbox" checked={m.canDrive} onChange={(e) => set('canDrive', e.target.checked)} /> Can drive (drop-off / pick-up)</label>}
        {m.role === 'child' && <label className="check"><input type="checkbox" checked={m.canStayAlone} onChange={(e) => set('canStayAlone', e.target.checked)} /> Can stay alone (never needs cover)</label>}
      </div>
      {m.role === 'adult' && (
        <fieldset>
          <legend>Regular work hours (count as busy; from-home hours still allow short drives)</legend>
          {m.workHours.map((w, i) => (
            <div className="row wrap work" key={i}>
              <div className="daypick">
                {dayNames.map((d) => {
                  const on = w.days.includes(d.key as Day);
                  return <button type="button" key={d.key} className={`pick small ${on ? 'on' : ''}`}
                    onClick={() => setBlock(i, { days: on ? w.days.filter((x) => x !== d.key) : [...w.days, d.key as Day] })}>{d.short}</button>;
                })}
              </div>
              <TimeInput value={w.start.slice(0, 5)} onChange={(v) => setBlock(i, { start: `${v}:00` })} required />
              <span>–</span>
              <TimeInput value={w.end.slice(0, 5)} onChange={(v) => setBlock(i, { end: `${v}:00` })} required />
              <label className="check"><input type="checkbox" checked={!!w.fromHome} onChange={(e) => setBlock(i, { fromHome: e.target.checked })} /> From home</label>
              <button type="button" className="link" onClick={() => set('workHours', m.workHours.filter((_, j) => j !== i))}>Remove</button>
            </div>
          ))}
          <button type="button" className="btn small ghost" onClick={() => set('workHours', [...m.workHours, { days: weekdays, start: '09:00:00', end: '17:00:00' }])}>+ Add work hours</button>
        </fieldset>
      )}
      {error && <div className="error">{error}</div>}
      <div className="row">
        <button className="btn primary">Save</button>
        <button type="button" className="btn ghost" onClick={onDone}>Cancel</button>
      </div>
    </form>
  );
}

export function PeopleEditor() {
  const app = useApp();
  const { members, palette } = app.boot;
  const [editing, setEditing] = useState<Member | null>(null);

  const remove = async (m: Member) => {
    try { await api.deleteMember(m.id); } catch (e) { app.toast(errorText(e), 'error'); }
  };

  return (
    <div className="people">
      {members.map((m) => editing?.id === m.id ? <MemberForm key={m.id} initial={editing} onDone={() => setEditing(null)} /> : (
        <div key={m.id} className="list-row">
          <span className="chip" style={{ ['--c' as string]: m.color }}><span className="dot">{m.name.slice(0, 1)}</span></span>
          <b>{m.name}</b>
          <span className="muted">{roleLabel[m.role]}{m.canDrive ? ' · drives' : ''}{m.canStayAlone ? ' · can stay alone' : ''}{m.workHours.length ? ' · work hours set' : ''}{m.aliases.length ? ` · "${m.aliases.join('", "')}"` : ''}</span>
          <span className="spacer" />
          <button className="link" onClick={() => setEditing(m)}>Edit</button>
          <button className="link danger-text" onClick={() => void remove(m)}>Remove</button>
        </div>
      ))}
      {editing && editing.id === '' && <MemberForm initial={editing} onDone={() => setEditing(null)} />}
      {!editing && (
        <div className="row">
          <button className="btn small" onClick={() => setEditing(blankMember(palette, members.map((x) => x.color), 'adult'))}>+ Adult</button>
          <button className="btn small" onClick={() => setEditing(blankMember(palette, members.map((x) => x.color), 'child'))}>+ Child</button>
          <button className="btn small" onClick={() => setEditing(blankMember(palette, members.map((x) => x.color), 'caregiver'))}>+ Caregiver</button>
          <button className="btn small" onClick={() => setEditing(blankMember(palette, members.map((x) => x.color), 'friend'))}>+ Friend</button>
        </div>
      )}
    </div>
  );
}

function PlaceForm({ initial, onDone }: { initial: Place; onDone: () => void }) {
  const app = useApp();
  const [p, setP] = useState<Place>(initial);
  const [error, setError] = useState<string | null>(null);
  const others = app.boot.places.filter((x) => x.id !== p.id);
  const save = async (e: React.FormEvent) => {
    e.preventDefault();
    try { await api.savePlace(p); onDone(); } catch (err) { setError(errorText(err)); }
  };
  return (
    <form className="card-form" onSubmit={save}>
      <div className="row wrap">
        <label className="grow">Name<input autoFocus value={p.name} onChange={(e) => setP({ ...p, name: e.target.value })} required /></label>
        {!p.isHome && <label>Minutes from home<input type="number" min={0} value={p.travelFromHome ?? ''} onChange={(e) => setP({ ...p, travelFromHome: e.target.value === '' ? null : Number(e.target.value) })} /></label>}
      </div>
      <label>Address<input value={p.address ?? ''} onChange={(e) => setP({ ...p, address: e.target.value || null })} /></label>
      {!p.isHome && others.filter((o) => !o.isHome).length > 0 && (
        <fieldset>
          <legend>Minutes to other places (optional)</legend>
          <div className="row wrap">
            {others.filter((o) => !o.isHome).map((o) => (
              <label key={o.id}>{o.name}<input type="number" min={0} value={p.travelTo[o.id] ?? ''} onChange={(e) => {
                const travelTo = { ...p.travelTo };
                if (e.target.value === '') delete travelTo[o.id]; else travelTo[o.id] = Number(e.target.value);
                setP({ ...p, travelTo });
              }} /></label>
            ))}
          </div>
        </fieldset>
      )}
      {error && <div className="error">{error}</div>}
      <div className="row">
        <button className="btn primary">Save</button>
        <button type="button" className="btn ghost" onClick={onDone}>Cancel</button>
      </div>
    </form>
  );
}

export function PlacesEditor() {
  const app = useApp();
  const [editing, setEditing] = useState<Place | null>(null);
  const remove = async (p: Place) => {
    try { await api.deletePlace(p.id); } catch (e) { app.toast(errorText(e), 'error'); }
  };
  return (
    <div className="places">
      <p className="muted small">Travel time to an event's place counts as busy time, for free time, conflicts and childcare.</p>
      {app.boot.places.map((p) => editing?.id === p.id ? <PlaceForm key={p.id} initial={editing} onDone={() => setEditing(null)} /> : (
        <div key={p.id} className="list-row">
          <b>{p.isHome ? <House aria-hidden /> : <MapPin aria-hidden />} {p.name}</b>
          <span className="muted">{p.address}{!p.isHome && (p.travelFromHome != null ? ` · ${p.travelFromHome} min from home` : ' · travel time unknown')}</span>
          <span className="spacer" />
          <button className="link" onClick={() => setEditing(p)}>Edit</button>
          {!p.isHome && <button className="link danger-text" onClick={() => void remove(p)}>Remove</button>}
        </div>
      ))}
      {editing && editing.id === '' && <PlaceForm initial={editing} onDone={() => setEditing(null)} />}
      {!editing && <button className="btn small" onClick={() => setEditing({ id: '', name: '', isHome: false, travelTo: {}, travelFromHome: null })}>+ Place</button>}
    </div>
  );
}
