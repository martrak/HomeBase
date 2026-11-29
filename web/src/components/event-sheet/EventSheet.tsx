import { CircleHelp, Sparkles, Star } from 'lucide-react';
import { useEffect, useMemo, useState } from 'react';
import { api, type CalendarEvent } from '../../api';
import { errorText, useApp, type SheetRequest } from '../../state';
import { addMinutes, dateKey, parse, stamp } from '../../time';
import { MemberPicker } from '../Chips';
import { SourceThumb } from '../ProposalCard';
import { ConfirmDelete, Sheet } from '../Sheet';
import { ChecklistFields } from './ChecklistFields';
import { ChildcareFields } from './ChildcareFields';
import { ReminderFields } from './ReminderFields';
import { RepeatFields } from './RepeatFields';
import { ScopeFields } from './ScopeFields';
import { WhenFields } from './WhenFields';
import { WhereFields } from './WhereFields';
import { categories, defaultInFeed, formDuration, fromEvent, needsRides, scopeLabel, toEvent, type Form, type Scope, type SetField, type UpdateForm } from './eventForm';

const titles: Record<SheetRequest['mode'], string> = { new: 'New event', edit: 'Edit event', proposal: 'Edit proposed event' };

/** Create or edit an event, or edit an event Claude proposed before accepting it. */
export function EventSheet({ request, onClose }: { request: SheetRequest; onClose: () => void }) {
  const app = useApp();
  const { boot } = app;
  const [form, setForm] = useState<Form | null>(null);
  const [series, setSeries] = useState<CalendarEvent | null>(null);
  const [scope, setScope] = useState<Scope>('occurrence');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [confirmDelete, setConfirmDelete] = useState(false);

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

  if (!form) return <Sheet title={titles[request.mode]} onClose={onClose}>{error ?? 'Loading…'}</Sheet>;

  const set: SetField = (k, v) => setForm((f) => (f ? { ...f, [k]: v } : f));
  const update: UpdateForm = (fn) => setForm((f) => (f ? fn(f) : f));
  const rides = needsRides(form, children);

  const save = async (e: React.FormEvent) => {
    e.preventDefault();
    const duration = formDuration(form);
    if (form.members.length === 0) { setError('Pick at least one family member.'); return; }
    if (duration !== null && duration <= 0) { setError('The event ends before it starts — check the end date and time.'); return; }
    setBusy(true);
    setError(null);
    try {
      const body = toEvent(form, {
        rides,
        seriesStart: isRecurring && scope === 'series' ? series?.start : undefined,
      });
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

  const footer = app.readOnly ? (
    <>
      <span className="spacer" />
      <button type="button" className="btn" onClick={onClose}>Close</button>
    </>
  ) : (
    <>
      {request.mode === 'edit' && (
        <ConfirmDelete confirming={confirmDelete} onConfirming={setConfirmDelete} label="Delete" busy={busy} onDelete={() => void remove()}
          question={`Delete ${isRecurring ? scopeLabel[scope] : 'this event'}?`} />
      )}
      {request.mode === 'edit' && !confirmDelete && (
        <button type="button" className="btn ghost ask-claude" onClick={() => app.askAbout(request.occurrence)} title="Start a prompt to the assistant about this event"><Sparkles aria-hidden /> Ask Claude…</button>
      )}
      <span className="spacer" />
      <button type="button" className="btn ghost" onClick={onClose}>Cancel</button>
      <button className="btn primary" disabled={busy}>{request.mode === 'proposal' ? 'Save and accept' : 'Save'}</button>
    </>
  );

  return (
    <Sheet title={app.readOnly ? 'Event' : titles[request.mode]} onClose={onClose} onSubmit={app.readOnly ? undefined : save} footer={footer} readOnly={app.readOnly}>
      <input className="title-input" autoFocus placeholder="Title" value={form.title} onChange={(e) => set('title', e.target.value)} required />

      <label className="field-label">Who</label>
      <MemberPicker members={boot.members} value={form.members} onChange={(v) => set('members', v)} />

      <WhenFields form={form} set={set} update={update} />
      {!(isRecurring && scope === 'occurrence') && <RepeatFields form={form} set={set} />}
      <WhereFields form={form} set={set} places={boot.places} />
      <ChildcareFields form={form} set={set} rides={rides} drivers={drivers} />
      <ChecklistFields form={form} set={set} occ={request.mode === 'edit' ? request.occurrence : undefined} />
      <ReminderFields form={form} set={set} />

      <div className="row wrap">
        <label>Category<select value={form.category} onChange={(e) => set('category', e.target.value)}>{categories.map((c) => <option key={c} value={c}>{c || 'None'}</option>)}</select></label>
        <label className="check"><input type="checkbox" checked={form.important} onChange={(e) => set('important', e.target.checked)} /> <Star className="fill star" aria-hidden /> Important date</label>
        <label className="check"><input type="checkbox" checked={form.inFeed ?? defaultInFeed(form)} onChange={(e) => set('inFeed', e.target.checked)} /> Show on calendar subscription</label>
      </div>
      {form.followUp && (
        <div className="follow-up-box">
          <CircleHelp aria-hidden />
          <span><b>Still to find out:</b> {form.followUp}</span>
          <button type="button" className="link" onClick={() => set('followUp', '')}>Mark answered</button>
        </div>
      )}
      <label className="field-label">Notes</label>
      <textarea rows={3} value={form.notes} onChange={(e) => set('notes', e.target.value)} />

      {isRecurring && <ScopeFields scope={scope} onChange={setScope} />}
      {series?.source && series.source !== 'manual' && (
        <p className="muted small">Added by {series.source.replace('_', ' ')}{series.sourceRef && <> · <SourceThumb path={series.sourceRef} /></>}</p>
      )}
      {error && <div className="error">{error}</div>}
    </Sheet>
  );
}
