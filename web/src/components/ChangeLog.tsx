import { Sparkles, User } from 'lucide-react';
import { useEffect, useState } from 'react';
import { api, type ChangeEntry } from '../api';
import { errorText, useApp } from '../state';
import { parse, shortDate, timeStr } from '../time';
import './ChangeLog.css';

/** The append-only change log, newest first, with undo. */
export function ChangeLog() {
  const app = useApp();
  const [changes, setChanges] = useState<ChangeEntry[] | null>(null);
  const [who, setWho] = useState<'all' | 'user' | 'assistant'>('all');

  useEffect(() => {
    api.changes(300).then(setChanges).catch((e) => app.toast(errorText(e), 'error'));
  }, [app.version]); // eslint-disable-line react-hooks/exhaustive-deps

  if (!changes) return <p className="muted">Loading…</p>;
  const list = changes.filter((c) => who === 'all' || c.actor === who);

  // A plain link can't send the access token, so the file is fetched and handed to the browser to save.
  const exportIcs = async () => {
    try {
      const url = await api.blobUrl('/api/export.ics');
      const a = document.createElement('a');
      a.href = url; a.download = 'homebase.ics'; a.click();
      setTimeout(() => URL.revokeObjectURL(url), 10_000);
    } catch (e) { app.toast(errorText(e), 'error'); }
  };

  const undo = async (c: ChangeEntry) => {
    try { await api.undo(c.seq); app.toast('Undone'); } catch (e) { app.toast(errorText(e), 'error'); }
  };

  return (
    <div className="changelog">
      <div className="review-actions">
        <select value={who} onChange={(e) => setWho(e.target.value as typeof who)}>
          <option value="all">Everyone</option>
          <option value="user">Changes by you</option>
          <option value="assistant">Changes by Claude</option>
        </select>
        <span className="spacer" />
        <button className="btn small ghost" onClick={() => void exportIcs()}>Export .ics</button>
      </div>
      {list.length === 0 && <p className="empty-note">No changes yet.</p>}
      {list.map((c) => (
        <div key={c.seq} className={`change ${c.undone ? 'undone' : ''}`}>
          <span className={`actor ${c.actor}`} title={c.actor === 'assistant' ? 'Claude (accepted by you)' : 'You'}>{c.actor === 'assistant' ? <Sparkles aria-hidden /> : <User aria-hidden />}</span>
          <span className="when">{shortDate(c.at)} {timeStr(parse(c.at))}</span>
          <span className="what">{c.summary}</span>
          {!app.readOnly && !c.undone && c.action !== 'undo' && ['event', 'member', 'place', 'gap', 'notes', 'settings'].includes(c.entity) && (
            <button className="link" onClick={() => void undo(c)}>Undo</button>
          )}
          {c.undone && <span className="muted small">undone</span>}
        </div>
      ))}
    </div>
  );
}
