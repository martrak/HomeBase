import { ArrowRight, Bell, Check, CircleHelp, FileText, ListChecks, MapPin, MessageCircleQuestionMark, Sparkles, Star, TriangleAlert, Undo2, X } from 'lucide-react';
import { useEffect, useState } from 'react';
import { createPortal } from 'react-dom';
import { api, type CalendarEvent, type ChecklistItem, type ImportInfo, type Problem, type Proposal } from '../api';
import { apiChat, useChat } from '../assistant/apiChat';
import { runPrompt } from '../assistant/draftBus';
import { errorText, useApp } from '../state';
import { clockLabel, dayNames, parse, range, shortDate, timeStr } from '../time';
import { describeRule } from '../recurrence';
import { remindersText, startMinutes } from '../reminders';
import { MemberChips } from './Chips';
import { Sheet } from './Sheet';
import './ProposalCard.css';

export type Review = (accept: string[], reject: string[], edits?: Record<string, CalendarEvent>) => Promise<void>;

/** Accept/reject proposals; in API mode the result is passed on to the chat so Claude can follow up. */
export function useReview(): { busy: boolean; review: Review } {
  const app = useApp();
  const [busy, setBusy] = useState(false);
  const review: Review = async (accept, reject, edits) => {
    setBusy(true);
    try {
      const r = await api.review(accept, reject, edits);
      // All accepted: the card turns into follow-up suggestions, and Claude hears about it with the next message.
      if (r.notice) {
        if (r.rejected === 0 && r.failed.length === 0) apiChat.holdReview(r.notice);
        else apiChat.notify(r.notice);
      }
      if (r.failed.length) app.toast(`Couldn't apply: ${r.failed.map((f) => `${f.summary} (${f.reason})`).join('; ')}`, 'error');
      else if (r.accepted) app.toast(`${r.accepted} accepted${r.rejected ? `, ${r.rejected} rejected` : ''}`);
      else if (r.rejected) app.toast(`${r.rejected} rejected`);
    } catch (e) {
      app.toast(errorText(e), 'error');
    } finally {
      setBusy(false);
    }
  };
  return { busy, review };
}

function ProblemLine({ p, fix = false }: { p: Problem; fix?: boolean }) {
  const settled = p.resolved || !!p.coveredBy;
  return (
    <div className={fix ? 'fix-line' : `problem-line ${settled ? 'resolved' : ''}`}>
      {fix ? <><Check aria-hidden /> Fixes: </> : settled ? <><Check aria-hidden /> </> : <><TriangleAlert aria-hidden /> </>}{p.message}{' '}
      <span className="muted">
        {shortDate(p.start)} {timeStr(parse(p.start))}–{timeStr(parse(p.end))}
        {p.resolved ? ' · marked fine' : p.coveredBy ? ` · covered by "${p.coveredBy}" if you accept both` : ''}
      </span>
    </div>
  );
}

/** Problems still open on a card: not marked fine, and not taken care of by another card. */
const openProblems = (p: Proposal) => p.problems.filter((x) => !x.resolved && !x.coveredBy);

function DraftDetails({ d, uncertain }: { d: CalendarEvent; uncertain: string[] }) {
  const app = useApp();
  const place = d.placeId ? app.boot.places.find((p) => p.id === d.placeId)?.name : d.address;
  return (
    <div className="draft">
      <div><b>{shortDate(d.start)}</b> {d.allDay ? range(d.start, d.end, true) : range(d.start, d.end)}{d.recurrence && <span className="muted" title={d.recurrence}> · {describeRule(d.recurrence)}</span>}</div>
      <div className="draft-meta">
        <MemberChips ids={d.members} uncertain={uncertain} label />
        {place && <span className="loc"><MapPin aria-hidden /> {place}</span>}
        {d.kind === 'care' && <span className="tag care">care</span>}
        {d.supervised && <span className="tag">supervised</span>}
        {d.kidsAlong && <span className="tag">kids along</span>}
        {d.allDay && d.busy === true && <span className="tag">away all day</span>}
        {d.allDay && d.busy === false && <span className="tag">reminder only</span>}
        {d.important && <span className="star"><Star className="fill" aria-hidden /></span>}
      </div>
      {d.notes && <div className="muted small">{d.notes}</div>}
      {d.followUp && <div className="follow-up-line small"><CircleHelp aria-hidden /> Still to find out: {d.followUp}</div>}
      {(d.checklist?.length ?? 0) > 0 && <div className="muted small"><ListChecks aria-hidden /> {checklistText(d.checklist!)}</div>}
      {(d.remindMinutes?.length ?? 0) > 0 && <div className="muted small"><Bell aria-hidden /> Reminder: {remindersText(d.remindMinutes, startMinutes(d.start, d.allDay), d.allDay)}</div>}
    </div>
  );
}

const dayAbbr = new Map(dayNames.map((d) => [d.key, d.abbr]));

function workHoursText(v: unknown): string {
  if (!Array.isArray(v) || v.length === 0) return 'none';
  return v.map((w: { days: string[]; start: string; end: string; fromHome?: boolean }) =>
    `${w.days.map((d) => dayAbbr.get(d) ?? d).join(', ')} ${clockLabel(w.start.slice(0, 5))}–${clockLabel(w.end.slice(0, 5))}${w.fromHome ? ' (from home)' : ''}`).join('; ');
}

/** "Goggles, Towel · before leaving there: Wet kit bag". */
function checklistText(items: ChecklistItem[]): string {
  if (items.length === 0) return 'none';
  const out = items.filter((i) => i.leg !== 'back').map((i) => i.text);
  const back = items.filter((i) => i.leg === 'back').map((i) => i.text);
  return [out.join(', '), back.length ? `before leaving there: ${back.join(', ')}` : ''].filter(Boolean).join(' · ');
}

const fieldNames: Record<string, string> = { remindMinutes: 'reminders', followUp: 'still to find out', placeId: 'place' };
const fieldLabel = (k: string) => fieldNames[k] ?? k.replace(/([A-Z])/g, ' $1').toLowerCase();

function ChangeDetails({ p }: { p: Proposal }) {
  const app = useApp();
  const before = (p.beforeValues ?? p.before) as Record<string, unknown> | null | undefined;
  const show = (k: string, v: unknown): string => {
    if (v === null || v === undefined || v === '') return '—';
    if (typeof v === 'boolean') return v ? 'yes' : 'no';
    if (k === 'workHours') return workHoursText(v);
    if ((k === 'wakingStart' || k === 'wakingEnd') && typeof v === 'string') return clockLabel(v.slice(0, 5));
    if (k === 'wfhDriveMinutes' || k === 'travelBufferMinutes') return `${v} min`;
    if (k === 'members' && Array.isArray(v)) return v.map((id) => app.member(String(id))?.name ?? id).join(', ');
    if (Array.isArray(v) && v.every((x) => typeof x === 'string')) return v.join(', ') || '—';
    if ((k === 'start' || k === 'end') && typeof v === 'string') return `${shortDate(v)} ${timeStr(parse(v))}`;
    if (k === 'recurrence' && typeof v === 'string') return describeRule(v);
    if (k === 'placeId') return app.boot.places.find((x) => x.id === v)?.name ?? String(v);
    if (k === 'driverOut' || k === 'driverBack') return app.member(String(v))?.name ?? String(v);
    if (k === 'checklist' && Array.isArray(v)) return checklistText(v as ChecklistItem[]);
    if (k === 'remindMinutes' && Array.isArray(v)) {
      const start = (p.changes?.start as string | undefined) ?? p.before?.start;
      const allDay = (p.changes?.allDay as boolean | undefined) ?? p.before?.allDay ?? false;
      return v.length ? remindersText(v as number[], start ? startMinutes(start, allDay) : 0, allDay) : 'none';
    }
    return typeof v === 'object' ? JSON.stringify(v) : String(v);
  };
  return (
    <table className="diff">
      <tbody>
        {Object.entries(p.changes ?? {}).map(([k, v]) => (
          <tr key={k}><th>{fieldLabel(k)}</th><td className="old">{show(k, before?.[k])}</td><td><ArrowRight aria-hidden /></td><td className="new">{show(k, v)}</td></tr>
        ))}
      </tbody>
    </table>
  );
}

/**
 * The file a proposal came from: an attachment, "import:<id>" (kept until 30 days after review, then "no longer
 * kept"). Files from the family PC ("imports/<name>") aren't served any more, so they show as no longer kept.
 */
export function SourceThumb({ path }: { path?: string | null }) {
  const importId = path?.startsWith('import:') ? Number(path.slice('import:'.length)) : null;
  const [info, setInfo] = useState<ImportInfo | null | 'missing'>(null);
  useEffect(() => {
    if (!importId) return;
    let live = true;
    api.importInfo(importId).then((i) => live && setInfo(i), () => live && setInfo('missing'));
    return () => { live = false; };
  }, [importId]);

  if (importId) {
    if (info === null) return null;
    if (info === 'missing' || info.status === 'deleted' || info.status === 'pending') return <span className="muted small"><FileText aria-hidden /> Source file no longer kept</span>;
    return <SourceLink load={() => api.importLink(importId)} name={info.name} image={info.contentType.startsWith('image/') && info.contentType !== 'image/heic'} />;
  }

  if (path?.startsWith('imports/')) return <span className="muted small"><FileText aria-hidden /> Source file no longer kept</span>;
  return null;
}

/**
 * A source file's thumbnail or link. Neither an <img> nor a new tab can send the access token, so the address is
 * fetched first: a short-lived signed link.
 */
function SourceLink({ load, name, image }: { load: () => Promise<string>; name: string; image: boolean }) {
  const [url, setUrl] = useState<string | null>(null);
  useEffect(() => {
    let live = true;
    let made: string | null = null;
    load().then((u) => { if (live) { made = u; setUrl(u); } }, () => {});
    return () => { live = false; if (made?.startsWith('blob:')) URL.revokeObjectURL(made); };
  }, []); // eslint-disable-line react-hooks/exhaustive-deps
  if (!url) return image ? null : <span className="muted small"><FileText aria-hidden /> {name}</span>;
  return image
    ? <a href={url} target="_blank" rel="noreferrer"><img className="thumb" src={url} alt="source" /></a>
    : <a className="muted small" href={url} target="_blank" rel="noreferrer"><FileText aria-hidden /> {name}</a>;
}

const plural = (n: number, one: string) => `${n} ${one}${n === 1 ? '' : 's'}`;

/**
 * A proposal's problems and fixes as one line of counts; tapping it lists them all. No resolution options: the
 * card is in the assistant pane, so they're sorted out by talking to Claude.
 */
function ProblemsSummary({ p }: { p: Proposal }) {
  const [open, setOpen] = useState(false);
  if (p.problems.length === 0 && p.fixes.length === 0) return null;
  const open_ = openProblems(p).length;
  const covered = p.problems.filter((x) => !x.resolved && x.coveredBy).length;
  const fine = p.problems.filter((x) => x.resolved).length;
  const parts = [
    open_ > 0 && plural(open_, 'conflict'),
    covered > 0 && `${covered} covered by another card`,
    fine > 0 && `${fine} marked fine`,
    p.fixes.length > 0 && `fixes ${p.fixes.length}`,
  ].filter(Boolean);
  return (
    <>
      <button type="button" className={`problems-count ${open_ > 0 ? 'bad' : 'good'}`} onClick={() => setOpen(true)} title="See the details and options">
        {open_ > 0 ? <TriangleAlert aria-hidden /> : <Check aria-hidden />} {parts.join(' · ')}
        <span className="problems-more">View</span>
      </button>
      {open && createPortal(
        <Sheet variant="dialog" title={`${p.summary}: ${parts.join(' · ')}`} onClose={() => setOpen(false)}>
          {p.problems.length > 0 && <h3 className="problems-head">{open_ > 0 ? plural(open_, 'conflict') : 'Taken care of'}</h3>}
          {p.problems.map((x, i) => <ProblemLine key={i} p={x} />)}
          {p.fixes.length > 0 && <h3 className="problems-head">Fixes</h3>}
          {p.fixes.map((x, i) => <ProblemLine key={`f${i}`} p={x} fix />)}
        </Sheet>,
        document.body,
      )}
    </>
  );
}

/** What a proposal did once it's applied: "Added", "Changed", "Removed", "Marked fine". */
export const doneVerb = (type: string) =>
  type === 'delete_event' || type === 'delete_holiday' ? 'Removed' : type.startsWith('update') ? 'Changed' : type === 'accept_gap' ? 'Marked fine' : 'Added';

/** Undo a change applied in auto mode, from its card. */
export type Revert = (p: Proposal) => Promise<void>;

/**
 * One proposal. Pending: Accept / Edit… / Reject. Applied in auto mode: the same details (what was added, the
 * before → after of a change), marked as done, with Revert, and the prompts for adding more detail an accepted one
 * gets. Its problems are a count that opens the list of them.
 */
export function ProposalCard({ p, busy, review, revert, inChat = false }: { p: Proposal; busy: boolean; review: Review; revert?: Revert; inChat?: boolean }) {
  const app = useApp();
  const applied = p.status === 'applied';
  const more = applied ? (p.afterAccept?.length ? p.afterAccept : detailPrompts(p, (id) => app.member(id))) : [];
  const edit = () => app.openSheet({
    mode: 'proposal', proposalId: p.id, draft: p.draft!,
    onSave: (e) => void review([p.id], [], { [p.id]: e }),
  });
  return (
    <article className={`proposal ${inChat ? 'in-chat' : ''} ${applied ? 'applied' : ''} ${openProblems(p).length ? 'has-problems' : ''}`}>
      <header>
        {applied
          ? <span className="ptype applied-tag"><Check aria-hidden /> {doneVerb(p.type)}</span>
          : <span className={`ptype ${p.type}`}>{p.carePlan ? 'care plan' : p.type.replace('_', ' ')}</span>}
        <b>{p.summary}</b>
      </header>
      {p.type === 'create_event' && p.draft && <DraftDetails d={p.draft} uncertain={p.uncertainMembers} />}
      {(p.type === 'update_event' || p.type === 'update_member' || p.type === 'update_settings') && <ChangeDetails p={p} />}
      {p.type === 'delete_event' && p.before && <div className="muted">Removes {p.before.title}{p.scope !== 'occurrence' ? ` (${p.scope})` : ''}</div>}
      {p.type === 'member' && p.member && (
        <div className="muted">{p.member.role}{p.member.canDrive ? ' · can drive' : ''}{p.member.aliases.length ? ` · also called ${p.member.aliases.join(', ')}` : ''}{p.member.birthday ? ` · born ${p.member.birthday}` : ''}</div>
      )}
      {p.type === 'holiday' && p.holiday && !(p.holiday.startTime && p.holiday.endTime) && (
        <div className="muted">Off: {p.holiday.off.length ? p.holiday.off.map((id) => app.member(id)?.name ?? id).join(', ') : 'nobody'}{(() => {
          const notOff = app.boot.members.filter((m) => m.role === 'adult' && !p.holiday!.off.includes(m.id));
          return notOff.length ? ` · not off: ${notOff.map((m) => m.name).join(', ')}` : '';
        })()}</div>
      )}
      {p.type === 'place' && p.place && <div className="muted">{p.place.address}{p.place.travelFromHome != null ? ` · ${p.place.travelFromHome} min from home` : ''}</div>}
      {p.sourceSnippet && <blockquote>{p.sourceSnippet}</blockquote>}
      <SourceThumb path={p.draft?.sourceRef} />
      {p.confidence && <div className="confidence">ⓘ {p.confidence}</div>}
      <ProblemsSummary p={p} />
      <PromptChips prompts={p.pointers} label="Tell Claude more to fill this in:" icon={<MessageCircleQuestionMark aria-hidden />} />
      {applied && !p.pointers?.length && <PromptChips prompts={more} label="Add more detail:" icon={<Sparkles aria-hidden />} />}
      {applied ? (
        <footer>
          <span className="applied-note">Done in auto mode</span>
          <span className="spacer" />
          <button className="btn small" disabled={busy || !revert} onClick={() => void revert?.(p)} title="Undo this change"><Undo2 aria-hidden /> Revert</button>
        </footer>
      ) : (
        <footer>
          <button className="btn small primary" disabled={busy} onClick={() => void review([p.id], [])}>Accept</button>
          {p.type === 'create_event' && <button className="btn small" disabled={busy} onClick={edit}>Edit…</button>}
          <button className="btn small ghost" disabled={busy} onClick={() => void review([], [p.id])}>Reject</button>
        </footer>
      )}
    </article>
  );
}

/**
 * An accepted proposal's follow-ups: what Claude could do next. Tapping one sends it as the user's message (so a
 * proposal it leads to takes this card's place).
 */
/** What a proposal that didn't go ahead says on its note. */
const undoneLabels: Record<string, string> = {
  rejected: 'Rejected', reverted: 'Reverted', withdrawn: 'Withdrawn', expired: 'Expired', failed: "Couldn't apply",
};

/**
 * A decided proposal, in the conversation: what its card turned into. "Added: Dentist, Tue 3 Dec 4pm" when it went
 * ahead, the latest ones (`prompts`) with chips for adding more detail (Claude's afterAccept, or worked out from what
 * the event is missing). One that didn't (rejected, reverted, ...) is struck through.
 *
 * `live` is its latest state from the proposal list, `outcome` how it ended when it was noted. One applied in auto
 * mode keeps its Revert here; reverting crossfades the note into a struck-through "Reverted" one.
 */
export function AcceptedNote({ summary, type, proposal, prompts, live, outcome, revert, busy = false }: {
  summary: string; type: string; proposal?: Proposal; prompts: boolean; live?: Proposal; outcome?: string; revert?: Revert; busy?: boolean;
}) {
  const app = useApp();
  const status = live?.status ?? outcome;
  const undone = status ? undoneLabels[status] : undefined;
  const canRevert = live?.status === 'applied' && !!revert;
  const done = undone ?? doneVerb(type);
  const list = undone || !prompts || !proposal ? [] : proposal.afterAccept?.length ? proposal.afterAccept : detailPrompts(proposal, (id) => app.member(id));
  // Keyed on the state, so a swap (to "Reverted") fades in rather than snapping.
  const state = undone ? status : 'done';
  return (
    <div className={`accepted-note ${undone ? 'reverted' : ''}`} role="status">
      <div className="accepted-line">
        <span key={`t-${state}`} className="accepted-tick">{status === 'reverted' ? <Undo2 aria-hidden /> : undone ? <X aria-hidden /> : <Check aria-hidden />}</span>
        <span key={`x-${state}`} className="accepted-text"><span className="accepted-what">{done}</span>{summary}</span>
        {canRevert && (
          <button type="button" className="btn small ghost accepted-revert" disabled={busy} title="Undo this change" onClick={() => void revert(live)}>
            <Undo2 aria-hidden /> Revert
          </button>
        )}
      </div>
      <PromptChips prompts={list} label="Add more detail:" icon={<Sparkles aria-hidden />} />
    </div>
  );
}

/**
 * Prompts for filling in an accepted event when Claude didn't suggest any: what it's missing that helps on the day
 * (what to bring first, then where it is, who drives a child there, a reminder). At most three.
 */
function detailPrompts(p: Proposal, member: (id: string) => { role: string } | undefined): string[] {
  const d = p.type === 'create_event' ? p.draft : null;
  if (!d) return [];
  const kids = d.members.some((id) => member(id)?.role === 'child');
  const out: string[] = [];
  // Anything people go out to (a place, kids, or a sort of event you pack for) gets a checklist first.
  const goesOut = !!(d.placeId || d.address) || kids || ['sport', 'medical', 'travel', 'school', 'social'].includes(d.category ?? '');
  if (!d.allDay && goesOut) out.push(d.checklist?.length ? 'Add to the list: …' : 'Add a packing list');
  if (!d.placeId && !d.address && !d.allDay) out.push("It's at…");
  if (kids && (d.placeId || d.address) && !d.driverOut && d.transport !== 'self' && d.transport !== 'arranged') out.push('The driver is…');
  if (!d.remindMinutes?.length) out.push(d.allDay ? 'Remind me the evening before' : 'Remind me an hour before');
  return out.slice(0, 3);
}

/**
 * Prompts Claude suggests on a card, as chips that read as things to say to it. One ending in "…" goes in the message
 * box to finish ("It ends at…"); a whole one is sent as it is. Sending one with proposals waiting refines them.
 */
function PromptChips({ prompts, label, icon }: { prompts?: string[]; label: string; icon: React.ReactNode }) {
  const { busy } = useChat();
  if (!prompts?.length) return null;
  return (
    <div className="prompt-chips">
      <div className="prompt-chips-label">{icon} {label}</div>
      <div className="prompt-chips-list">
        {prompts.map((s, i) => {
          const open = /(…|\.\.\.)\s*$/.test(s);
          return (
            <button key={i} type="button" className="prompt-chip" disabled={busy && !open}
              title={open ? 'Finish this in the message box' : 'Send this to Claude'}
              onClick={() => runPrompt(s, (t) => apiChat.send(t))}>
              <span className="prompt-chip-quote">“</span>{s}<span className="prompt-chip-quote">”</span>
            </button>
          );
        })}
      </div>
    </div>
  );
}
