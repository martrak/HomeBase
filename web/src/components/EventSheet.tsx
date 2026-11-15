import { useEffect, useMemo, useState } from 'react';
import { api, type CalendarEvent, type Kind, type TransportMode } from '../api';
import { errorText, useApp, type SheetRequest } from '../state';
import { addDays, addMinutes, dateKey, hhmm, parse, shortDate, stamp } from '../time';
import { MemberPicker } from './Chips';
import { TimeInput } from './TimeInput';

const presets: { key: string; label: string; rule: string }[] = [
  { key: 'none', label: 'Does not repeat', rule: '' },
  { key: 'daily', label: 'Every day', rule: 'FREQ=DAILY' },
  { key: 'weekdays', label: 'Every weekday (Mon–Fri)', rule: 'FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR' },
  { key: 'weekly', label: 'Every week', rule: 'FREQ=WEEKLY' },
  { key: 'biweekly', label: 'Every 2 weeks', rule: 'FREQ=WEEKLY;INTERVAL=2' },
  { key: 'monthly', label: 'Every month', rule: 'FREQ=MONTHLY' },
  { key: 'yearly', label: 'Every year', rule: 'FREQ=YEARLY' },
  { key: 'custom', label: 'Custom (RRULE)…', rule: '' },
];

const categories = ['', 'school', 'work', 'medical', 'sport', 'social', 'travel', 'other'];

interface Form {
  title: string; members: string[]; allDay: boolean; date: string; startTime: string; endDate: string; endTime: string;
  repeat: string; customRule: string; until: string; location: string; address: string; kind: Kind; supervised: boolean;
  kidsAlong: boolean; transport: TransportMode | ''; transportNote: string; driverOut: string; driverBack: string;
  category: string; important: boolean; notes: string; travelIn: string; travelOut: string;
}

function splitRule(rule?: string | null): { repeat: string; custom: string; until: string } {
  if (!rule) return { repeat: 'none', custom: '', until: '' };
  const parts = rule.split(';');
  const untilPart = parts.find((p) => p.toUpperCase().startsWith('UNTIL='));
  const rest = parts.filter((p) => !p.toUpperCase().startsWith('UNTIL=')).join(';').toUpperCase();
  const preset = presets.find((p) => p.rule && p.rule === rest);
  const u = untilPart?.slice(6) ?? '';
  const until = u.length >= 8 ? `${u.slice(0, 4)}-${u.slice(4, 6)}-${u.slice(6, 8)}` : '';
  return preset ? { repeat: preset.key, custom: '', until } : { repeat: 'custom', custom: rule, until: '' };
}

function fromEvent(e: Partial<CalendarEvent>, start: string, end: string): Form {
  const s = parse(start);
  const en = parse(end);
  const allDay = e.allDay ?? false;
  const endShown = allDay ? addDays(en, -1) : en;
  const r = splitRule(e.recurrence);
  return {
    title: e.title ?? '', members: e.members ?? [], allDay,
    date: dateKey(s), startTime: hhmm(s), endDate: dateKey(endShown), endTime: hhmm(en),
    repeat: r.repeat, customRule: r.custom, until: r.until,
    location: e.placeId ?? (e.address ? '__address' : ''), address: e.address ?? '',
    kind: e.kind ?? 'normal', supervised: e.supervised ?? false, kidsAlong: e.kidsAlong ?? false,
    transport: e.transport ?? '', transportNote: e.transportNote ?? '', driverOut: e.driverOut ?? '', driverBack: e.driverBack ?? '',
    category: e.category ?? '', important: e.important ?? false, notes: e.notes ?? '',
    travelIn: e.travelIn?.toString() ?? '', travelOut: e.travelOut?.toString() ?? '',
  };
}

const lengths = [
  { mins: 15, label: '15m' }, { mins: 30, label: '30m' }, { mins: 45, label: '45m' }, { mins: 60, label: '1h' },
  { mins: 90, label: '1½h' }, { mins: 120, label: '2h' }, { mins: 180, label: '3h' },
];

function durationLabel(mins: number): string {
  if (mins <= 0) return 'ends before it starts';
  const h = Math.floor(mins / 60);
  const m = Math.round(mins % 60);
  return h && m ? `${h}h ${m}m` : h ? `${h}h` : `${m}m`;
}

export function EventSheet({ request, onClose }: { request: SheetRequest; onClose: () => void }) {
  const app = useApp();
  const { boot } = app;
  const [form, setForm] = useState<Form | null>(null);
  const [series, setSeries] = useState<CalendarEvent | null>(null);
  const [scope, setScope] = useState<'occurrence' | 'following' | 'series'>('occurrence');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [confirmDelete, setConfirmDelete] = useState(false);
  const [showEndDate, setShowEndDate] = useState(false);

  useEffect(() => {
    if (request.mode === 'new') {
      const start = request.draft?.start ?? `${dateKey(parse(boot.now))}T09:00:00`;
      const end = request.draft?.end ?? stamp(addMinutes(parse(start), 60));
      setForm(fromEvent({ kind: 'normal', ...request.draft }, start, end));
    } else if (request.mode === 'proposal') {
      setForm(fromEvent(request.draft, request.draft.start, request.draft.end));
    } else {
      const o = request.occurrence;
      api.getEvent(o.eventId).then((e) => {
        setSeries(e);
        setForm(fromEvent(e, o.start, o.end));
      }).catch((e) => setError(errorText(e)));
    }
  }, [request, boot.now]);

  const isRecurring = request.mode === 'edit' && !!series?.recurrence && request.occurrence.id.includes('@');
  const children = useMemo(() => new Set(boot.members.filter((m) => m.role === 'child').map((m) => m.id)), [boot.members]);
  const drivers = boot.members.filter((m) => m.canDrive);

  if (!form) return <div className="sheet-backdrop" onClick={onClose}><div className="sheet" onClick={(e) => e.stopPropagation()}>{error ?? 'Loading…'}</div></div>;

  const set = <K extends keyof Form>(k: K, v: Form[K]) => setForm((f) => (f ? { ...f, [k]: v } : f));
  const hasChild = form.members.some((m) => children.has(m));
  const hasLocation = form.location !== '' && form.location !== 'home';
  // Kids need rides to events away from home; supervised ones (school, practice) even when no place is set.
  const needsRides = hasChild && form.location !== 'home' && (hasLocation || form.supervised);

  const duration = form.allDay ? null
    : (parse(`${form.endDate || form.date}T${form.endTime}:00`).getTime() - parse(`${form.date}T${form.startTime}:00`).getTime()) / 60000;

  const setLength = (mins: number) => setForm((f) => {
    if (!f) return f;
    const end = new Date(parse(`${f.date}T${f.startTime}:00`).getTime() + mins * 60000);
    return { ...f, endDate: dateKey(end), endTime: hhmm(end) };
  });

  const build = (): Partial<CalendarEvent> => {
    let start = form.allDay ? `${form.date}T00:00:00` : `${form.date}T${form.startTime}:00`;
    let end = form.allDay ? `${dateKey(addDays(parse(form.endDate || form.date), 1))}T00:00:00` : `${form.endDate || form.date}T${form.endTime}:00`;
    if (request.mode === 'edit' && isRecurring && scope === 'series' && series) {
      // Keep the series' first date; apply the new times and length.
      const duration = parse(end).getTime() - parse(start).getTime();
      const first = dateKey(parse(series.start));
      start = form.allDay ? `${first}T00:00:00` : `${first}T${form.startTime}:00`;
      end = stamp(new Date(parse(start).getTime() + duration));
    }
    let recurrence: string | null = null;
    if (form.repeat === 'custom') recurrence = form.customRule.trim() || null;
    else if (form.repeat !== 'none') {
      recurrence = presets.find((p) => p.key === form.repeat)!.rule;
      if (form.until) recurrence += `;UNTIL=${form.until.replaceAll('-', '')}`;
    }
    const placeId = form.location && form.location !== '__address' ? form.location : null;
    return {
      title: form.title, members: form.members, allDay: form.allDay, start, end, recurrence,
      placeId, address: form.location === '__address' ? form.address : null,
      kind: form.kind, supervised: form.supervised, kidsAlong: form.kidsAlong,
      transport: needsRides && form.transport ? form.transport : null,
      transportNote: form.transport === 'arranged' ? form.transportNote : null,
      driverOut: needsRides && form.driverOut ? form.driverOut : null,
      driverBack: needsRides && form.driverBack ? form.driverBack : null,
      category: form.category || null, important: form.important, notes: form.notes || null,
      travelIn: form.travelIn === '' ? null : Number(form.travelIn), travelOut: form.travelOut === '' ? null : Number(form.travelOut),
      remindMinutes: series?.remindMinutes ?? [],
    };
  };

  const save = async (e: React.FormEvent) => {
    e.preventDefault();
    if (form.members.length === 0) { setError('Pick at least one family member.'); return; }
    if (!form.allDay && duration !== null && duration <= 0) { setError('The event ends before it starts — check the end date and time.'); return; }
    setBusy(true);
    setError(null);
    try {
      const body = build();
      if (request.mode === 'new') await api.createEvent(body);
      else if (request.mode === 'proposal') request.onSave({ ...request.draft, ...body } as CalendarEvent);
      else await api.updateOccurrence(request.occurrence.id, isRecurring ? scope : 'occurrence', body);
      onClose();
    } catch (err) {
      setError(errorText(err));
    } finally {
      setBusy(false);
    }
  };

  const remove = async () => {
    if (request.mode !== 'edit') return;
    setBusy(true);
    try {
      await api.deleteOccurrence(request.occurrence.id, isRecurring ? scope : 'series');
      onClose();
    } catch (err) {
      setError(errorText(err));
      setBusy(false);
    }
  };

  const title = request.mode === 'new' ? 'New event' : request.mode === 'proposal' ? 'Edit proposed event' : 'Edit event';

  return (
    <div className="sheet-backdrop" onClick={onClose}>
      <form className="sheet" onClick={(e) => e.stopPropagation()} onSubmit={save}>
        <header className="sheet-head">
          <h2>{title}</h2>
          <button type="button" className="btn ghost" onClick={onClose} aria-label="Close">✕</button>
        </header>
        <div className="sheet-body">
          <input className="title-input" autoFocus placeholder="Title" value={form.title} onChange={(e) => set('title', e.target.value)} required />

          <label className="field-label">Who</label>
          <MemberPicker members={boot.members} value={form.members} onChange={(v) => set('members', v)} />

          <div className="row">
            <label className="check"><input type="checkbox" checked={form.allDay} onChange={(e) => set('allDay', e.target.checked)} /> All day</label>
          </div>
          <div className="row wrap">
            <label>Starts<input type="date" value={form.date} onChange={(e) => {
              const d = e.target.value;
              if (!d) return;
              // Move the end by the same number of days so the event keeps its length.
              setForm((f) => {
                if (!f) return f;
                const shift = Math.round((parse(d).getTime() - parse(f.date).getTime()) / 86400000);
                return { ...f, date: d, endDate: dateKey(addDays(parse(f.endDate || f.date), shift)) };
              });
            }} required /></label>
            {!form.allDay && <label>From<TimeInput aria-label="Start time" value={form.startTime} required onChange={(v) => {
              setForm((f) => {
                if (!f) return f;
                const len = parse(`${f.endDate}T${f.endTime}:00`).getTime() - parse(`${f.date}T${f.startTime}:00`).getTime();
                const newEnd = new Date(parse(`${f.date}T${v}:00`).getTime() + Math.max(len, 0));
                return { ...f, startTime: v, endDate: dateKey(newEnd), endTime: hhmm(newEnd) };
              });
            }} /></label>}
            {!form.allDay && <label>To<TimeInput aria-label="End time" value={form.endTime} required from={form.endDate === form.date || form.endDate === dateKey(addDays(parse(form.date), 1)) ? form.startTime : undefined} onChange={(v) => {
              setForm((f) => {
                if (!f) return f;
                // Same-day or overnight events: pick the end date that makes this end time come after the start.
                // Longer multi-day events keep the end date the person chose.
                const nextDay = dateKey(addDays(parse(f.date), 1));
                if (f.endDate !== f.date && f.endDate !== nextDay) return { ...f, endTime: v };
                return { ...f, endTime: v, endDate: v > f.startTime ? f.date : nextDay };
              });
            }} /></label>}
            {(form.allDay || showEndDate || form.endDate !== form.date) && (
              <label>{form.allDay ? 'Ends' : 'End date'}<input type="date" value={form.endDate} min={form.date} onChange={(e) => set('endDate', e.target.value)} /></label>
            )}
          </div>
          {!form.allDay && (
            <div className="row wrap length-row">
              <span className="length-label">Length</span>
              {lengths.map((l) => (
                <button type="button" key={l.mins} className={`pick small ${duration === l.mins ? 'on' : ''}`} onClick={() => setLength(l.mins)}>{l.label}</button>
              ))}
              {duration !== null && !lengths.some((l) => l.mins === duration) && (
                <span className={`duration ${duration <= 0 ? 'bad' : ''}`}>{durationLabel(duration)}</span>
              )}
              {form.endDate !== form.date && duration !== null && duration > 0 && (
                <span className="tag">{form.endDate === dateKey(addDays(parse(form.date), 1)) ? 'ends next day' : `ends ${shortDate(form.endDate)}`}</span>
              )}
              {!showEndDate && form.endDate === form.date && (
                <button type="button" className="link small" onClick={() => setShowEndDate(true)}>Ends on another day…</button>
              )}
            </div>
          )}

          {!(request.mode === 'edit' && isRecurring && scope === 'occurrence') && (
            <div className="row wrap">
              <label>Repeats
                <select value={form.repeat} onChange={(e) => set('repeat', e.target.value)}>
                  {presets.map((p) => <option key={p.key} value={p.key}>{p.label}</option>)}
                </select>
              </label>
              {form.repeat === 'custom' && <label className="grow">Rule<input placeholder="FREQ=WEEKLY;BYDAY=TU,TH" value={form.customRule} onChange={(e) => set('customRule', e.target.value)} /></label>}
              {form.repeat !== 'none' && form.repeat !== 'custom' && <label>Until<input type="date" value={form.until} onChange={(e) => set('until', e.target.value)} /></label>}
            </div>
          )}

          <div className="row wrap">
            <label className="grow">Where
              <select value={form.location} onChange={(e) => set('location', e.target.value)}>
                <option value="">No location</option>
                {boot.places.map((p) => <option key={p.id} value={p.id}>{p.name}{p.isHome ? ' (home)' : ''}{p.travelFromHome ? ` · ${p.travelFromHome} min` : ''}</option>)}
                <option value="__address">Other address…</option>
              </select>
            </label>
            {form.location === '__address' && <label className="grow">Address<input value={form.address} onChange={(e) => set('address', e.target.value)} /></label>}
          </div>
          {hasLocation && (
            <div className="row wrap">
              <label>Travel there (min)<input type="number" min={0} placeholder="auto" value={form.travelIn} onChange={(e) => set('travelIn', e.target.value)} /></label>
              <label>Travel back (min)<input type="number" min={0} placeholder="auto" value={form.travelOut} onChange={(e) => set('travelOut', e.target.value)} /></label>
            </div>
          )}

          <fieldset className="cover">
            <legend>Childcare</legend>
            <label className="check"><input type="checkbox" checked={form.kind === 'care'} onChange={(e) => set('kind', e.target.checked ? 'care' : 'normal')} /> Care event (someone looks after the children listed)</label>
            <label className="check"><input type="checkbox" checked={form.supervised} onChange={(e) => set('supervised', e.target.checked)} /> Supervised (school, camp, coached practice)</label>
            <label className="check"><input type="checkbox" checked={form.kidsAlong} onChange={(e) => set('kidsAlong', e.target.checked)} /> Kids come along with the adults</label>
            {needsRides && (
              <div className="row wrap">
                <label>Getting there
                  <select value={form.transport} onChange={(e) => set('transport', e.target.value as TransportMode | '')}>
                    <option value="">Needs a ride (default)</option>
                    <option value="needs_ride">Needs a ride</option>
                    <option value="self">Goes by themselves</option>
                    <option value="arranged">Arranged (carpool…)</option>
                  </select>
                </label>
                {form.transport === 'arranged'
                  ? <label className="grow">Who<input value={form.transportNote} onChange={(e) => set('transportNote', e.target.value)} placeholder="Carpool with the Smiths" /></label>
                  : <>
                    <label>Drop-off<select value={form.driverOut} onChange={(e) => set('driverOut', e.target.value)}><option value="">{form.supervised ? 'Not set' : 'Anyone free'}</option>{drivers.map((d) => <option key={d.id} value={d.id}>{d.name}</option>)}</select></label>
                    <label>Pick-up<select value={form.driverBack} onChange={(e) => set('driverBack', e.target.value)}><option value="">{form.supervised ? 'Not set' : 'Anyone free'}</option>{drivers.map((d) => <option key={d.id} value={d.id}>{d.name}</option>)}</select></label>
                  </>}
              </div>
            )}
          </fieldset>

          <div className="row wrap">
            <label>Category<select value={form.category} onChange={(e) => set('category', e.target.value)}>{categories.map((c) => <option key={c} value={c}>{c || 'None'}</option>)}</select></label>
            <label className="check"><input type="checkbox" checked={form.important} onChange={(e) => set('important', e.target.checked)} /> ★ Important date</label>
          </div>
          <label className="field-label">Notes</label>
          <textarea rows={3} value={form.notes} onChange={(e) => set('notes', e.target.value)} />

          {isRecurring && (
            <fieldset className="scope">
              <legend>This is a repeating event. Apply changes to</legend>
              <label className="check"><input type="radio" checked={scope === 'occurrence'} onChange={() => setScope('occurrence')} /> This day only</label>
              <label className="check"><input type="radio" checked={scope === 'following'} onChange={() => setScope('following')} /> This and following</label>
              <label className="check"><input type="radio" checked={scope === 'series'} onChange={() => setScope('series')} /> All of them</label>
            </fieldset>
          )}
          {series?.source && series.source !== 'manual' && <p className="muted small">Added by {series.source.replace('_', ' ')}{series.sourceRef ? ` · ${series.sourceRef}` : ''}</p>}
          {error && <div className="error">{error}</div>}
        </div>
        <footer className="sheet-foot">
          {request.mode === 'edit' && (confirmDelete
            ? <><span className="muted">Delete {isRecurring ? (scope === 'occurrence' ? 'this day' : scope === 'following' ? 'this and following' : 'the whole series') : 'this event'}?</span>
              <button type="button" className="btn danger" disabled={busy} onClick={() => void remove()}>Delete</button>
              <button type="button" className="btn ghost" onClick={() => setConfirmDelete(false)}>Keep</button></>
            : <button type="button" className="btn ghost danger-text" onClick={() => setConfirmDelete(true)}>Delete…</button>)}
          {request.mode === 'edit' && !confirmDelete && (
            <button type="button" className="btn ghost" onClick={() => app.askAbout(request.occurrence)} title="Start a prompt to the assistant about this event">✦ Ask Claude…</button>
          )}
          <span className="spacer" />
          <button type="button" className="btn ghost" onClick={onClose}>Cancel</button>
          <button className="btn primary" disabled={busy}>{request.mode === 'proposal' ? 'Save and accept' : 'Save'}</button>
        </footer>
      </form>
    </div>
  );
}
