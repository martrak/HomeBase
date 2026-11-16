import { useState } from 'react';
import { api, type CalendarEvent, type Problem, type Proposal } from '../api';
import { getApiKey } from '../assistant/apiKey';
import { apiChat } from '../assistant/apiChat';
import { errorText, useApp } from '../state';
import { clockLabel, dayNames, parse, range, shortDate, timeStr } from '../time';
import { MemberChips } from './Chips';
import './ReviewList.css';

const statusLabel: Record<string, string> = {
  accepted: 'Accepted', rejected: 'Rejected', auto_accepted: 'Auto-accepted', expired: 'Expired', withdrawn: 'Withdrawn', failed: 'Failed',
};

function ProblemLine({ p, fix = false }: { p: Problem; fix?: boolean }) {
  return (
    <div className={fix ? 'fix-line' : 'problem-line'}>
      {fix ? '✓ Fixes: ' : '⚠ '}{p.message} <span className="muted">{shortDate(p.start)} {timeStr(parse(p.start))}–{timeStr(parse(p.end))}</span>
    </div>
  );
}

function DraftDetails({ d, uncertain }: { d: CalendarEvent; uncertain: string[] }) {
  const app = useApp();
  const place = d.placeId ? app.boot.places.find((p) => p.id === d.placeId)?.name : d.address;
  return (
    <div className="draft">
      <div><b>{shortDate(d.start)}</b> {d.allDay ? range(d.start, d.end, true) : range(d.start, d.end)}{d.recurrence && <span className="muted"> · repeats {d.recurrence}</span>}</div>
      <div className="draft-meta">
        <MemberChips ids={d.members} uncertain={uncertain} label />
        {place && <span className="loc">📍 {place}</span>}
        {d.kind === 'care' && <span className="tag care">care</span>}
        {d.supervised && <span className="tag">supervised</span>}
        {d.kidsAlong && <span className="tag">kids along</span>}
        {d.important && <span className="star">★</span>}
      </div>
      {d.notes && <div className="muted small">{d.notes}</div>}
    </div>
  );
}

const dayAbbr = new Map(dayNames.map((d) => [d.key, d.abbr]));

function workHoursText(v: unknown): string {
  if (!Array.isArray(v) || v.length === 0) return 'none';
  return v.map((w: { days: string[]; start: string; end: string; fromHome?: boolean }) =>
    `${w.days.map((d) => dayAbbr.get(d) ?? d).join(', ')} ${clockLabel(w.start.slice(0, 5))}–${clockLabel(w.end.slice(0, 5))}${w.fromHome ? ' (from home)' : ''}`).join('; ');
}

const fieldLabel = (k: string) => k.replace(/([A-Z])/g, ' $1').toLowerCase();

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
    if (k === 'placeId') return app.boot.places.find((x) => x.id === v)?.name ?? String(v);
    if (k === 'driverOut' || k === 'driverBack') return app.member(String(v))?.name ?? String(v);
    return typeof v === 'object' ? JSON.stringify(v) : String(v);
  };
  return (
    <table className="diff">
      <tbody>
        {Object.entries(p.changes ?? {}).map(([k, v]) => (
          <tr key={k}><th>{fieldLabel(k)}</th><td className="old">{show(k, before?.[k])}</td><td>→</td><td className="new">{show(k, v)}</td></tr>
        ))}
      </tbody>
    </table>
  );
}

function SourceThumb({ path }: { path?: string | null }) {
  if (!path || !path.startsWith('imports/')) return null;
  const name = path.slice('imports/'.length);
  const isImage = /\.(png|jpe?g|gif|webp)$/i.test(name);
  return isImage
    ? <a href={`/api/imports/${encodeURIComponent(name)}`} target="_blank" rel="noreferrer"><img className="thumb" src={`/api/imports/${encodeURIComponent(name)}`} alt="source" /></a>
    : <a className="muted small" href={`/api/imports/${encodeURIComponent(name)}`} target="_blank" rel="noreferrer">📄 {name}</a>;
}

export function ReviewList({ proposals }: { proposals: Proposal[] }) {
  const app = useApp();
  const [busy, setBusy] = useState(false);
  const [showDone, setShowDone] = useState(false);
  const pending = proposals.filter((p) => p.status === 'pending').sort((a, b) => a.createdAt.localeCompare(b.createdAt));
  const done = proposals.filter((p) => p.status !== 'pending').slice(0, 30);

  const review = async (accept: string[], reject: string[], edits?: Record<string, CalendarEvent>) => {
    setBusy(true);
    try {
      const r = await api.review(accept, reject, edits);
      if (r.notice && getApiKey()) apiChat.notify(r.notice);
      if (r.failed.length) app.toast(`Couldn't apply: ${r.failed.map((f) => `${f.summary} (${f.reason})`).join('; ')}`, 'error');
      else if (r.accepted) app.toast(`${r.accepted} accepted${r.rejected ? `, ${r.rejected} rejected` : ''}`);
      else if (r.rejected) app.toast(`${r.rejected} rejected`);
    } catch (e) {
      app.toast(errorText(e), 'error');
    } finally {
      setBusy(false);
    }
  };

  const edit = (p: Proposal) => app.openSheet({
    mode: 'proposal', proposalId: p.id, draft: p.draft!,
    onSave: (e) => void review([p.id], [], { [p.id]: e }),
  });

  return (
    <div className="review">
      {pending.length === 0 ? (
        <p className="empty-note">Nothing to review. When Claude suggests adding, changing or removing something, it shows up here first — nothing changes until you accept.</p>
      ) : (
        <div className="review-actions">
          <span>{pending.length} waiting for you</span>
          <span className="spacer" />
          <button className="btn small" disabled={busy} onClick={() => void review(pending.map((p) => p.id), [])}>Accept all</button>
          <button className="btn small ghost" disabled={busy} onClick={() => void review([], pending.map((p) => p.id))}>Reject all</button>
        </div>
      )}
      {pending.map((p) => (
        <article key={p.id} className={`proposal ${p.problems.length ? 'has-problems' : ''}`}>
          <header>
            <span className={`ptype ${p.type}`}>{p.carePlan ? 'care plan' : p.type.replace('_', ' ')}</span>
            <b>{p.summary}</b>
          </header>
          {p.type === 'create_event' && p.draft && <DraftDetails d={p.draft} uncertain={p.uncertainMembers} />}
          {(p.type === 'update_event' || p.type === 'update_member' || p.type === 'update_settings') && <ChangeDetails p={p} />}
          {p.type === 'delete_event' && p.before && <div className="muted">Removes {p.before.title}{p.scope !== 'occurrence' ? ` (${p.scope})` : ''}</div>}
          {p.type === 'member' && p.member && (
            <div className="muted">{p.member.role}{p.member.canDrive ? ' · can drive' : ''}{p.member.aliases.length ? ` · also called ${p.member.aliases.join(', ')}` : ''}{p.member.birthday ? ` · born ${p.member.birthday}` : ''}</div>
          )}
          {p.type === 'holiday' && p.holiday && (
            <div className="muted">Off: {p.holiday.off.length ? p.holiday.off.map((id) => app.member(id)?.name ?? id).join(', ') : 'nobody'}{(() => {
              const working = app.boot.members.filter((m) => m.role === 'adult' && !p.holiday!.off.includes(m.id));
              return working.length ? ` · still working: ${working.map((m) => m.name).join(', ')}` : '';
            })()}</div>
          )}
          {p.type === 'place' && p.place && <div className="muted">{p.place.address}{p.place.travelFromHome != null ? ` · ${p.place.travelFromHome} min from home` : ''}</div>}
          {p.sourceSnippet && <blockquote>{p.sourceSnippet}</blockquote>}
          <SourceThumb path={p.draft?.sourceRef} />
          {p.confidence && <div className="confidence">ⓘ {p.confidence}</div>}
          {p.problems.map((x, i) => <ProblemLine key={i} p={x} />)}
          {p.fixes.map((x, i) => <ProblemLine key={`f${i}`} p={x} fix />)}
          <footer>
            <button className="btn small primary" disabled={busy} onClick={() => void review([p.id], [])}>Accept</button>
            {p.type === 'create_event' && <button className="btn small" disabled={busy} onClick={() => edit(p)}>Edit…</button>}
            <button className="btn small ghost" disabled={busy} onClick={() => void review([], [p.id])}>Reject</button>
          </footer>
        </article>
      ))}
      {done.length > 0 && (
        <div className="done">
          <button className="link" onClick={() => setShowDone((s) => !s)}>{showDone ? '▾' : '▸'} Recent decisions ({done.length})</button>
          {showDone && done.map((p) => (
            <div key={p.id} className={`done-line ${p.status}`}>
              <span className="pstatus">{statusLabel[p.status] ?? p.status}</span> {p.summary}
              {p.reason && <span className="muted"> · {p.reason}</span>}
            </div>
          ))}
        </div>
      )}
    </div>
  );
}
