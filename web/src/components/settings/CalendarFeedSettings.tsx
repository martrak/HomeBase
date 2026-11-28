import { useEffect, useState } from 'react';
import { api, type FeedLinkKind, type FeedLinks } from '../../api';
import { errorText, useApp } from '../../state';

const LINKS: { kind: FeedLinkKind; title: string; about: string }[] = [
  { kind: 'calendar', title: 'Calendar', about: "The household's events in your phone's Calendar app, for its Up Next and List widgets." },
  { kind: 'gaps', title: 'Childcare gaps calendar', about: "A second calendar with only the open care and ride gaps for the next six weeks, shown red. A gap disappears once it's covered or marked fine." },
  { kind: 'widget', title: 'Gaps widget', about: 'A Home or Lock Screen widget listing the gaps three weeks out, using the free Scriptable app.' },
];

/**
 * Subscription links for the phone: the calendar, a calendar of just the childcare gaps, and the gaps widget. Each
 * carries its own key instead of a sign-in; only its hash is kept on the server, so a link is shown once, when it's
 * made. Making one stops the old one of that kind working and leaves the others alone; turning off stops them all.
 */
export function CalendarFeedSettings() {
  const app = useApp();
  const [status, setStatus] = useState<FeedLinks | null>(null);
  const [made, setMade] = useState<Partial<Record<FeedLinkKind, string>>>({});
  const [script, setScript] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    api.calendarFeed().then(setStatus).catch(() => {});
    // Fetched ahead, so "Copy widget script" copies within the tap (iOS won't after an await).
    fetch('/widgets/care-gaps.js').then((r) => r.ok ? r.text() : Promise.reject()).then(setScript).catch(() => {});
  }, []);

  const make = async (kind: FeedLinkKind) => {
    setBusy(true);
    try {
      const r = await api.makeCalendarFeed(kind);
      setStatus(r.status);
      setMade((m) => ({ ...m, [kind]: r.url }));
    } catch (e) { app.toast(errorText(e), 'error'); }
    finally { setBusy(false); }
  };

  const turnOff = async () => {
    setBusy(true);
    try {
      setStatus(await api.removeCalendarFeed());
      setMade({});
      app.toast('Links turned off');
    } catch (e) { app.toast(errorText(e), 'error'); }
    finally { setBusy(false); }
  };

  const copy = async (text: string, what: string) => {
    try { await navigator.clipboard.writeText(text); app.toast(what); } catch { app.toast('Couldn\'t copy: select it and copy', 'error'); }
  };

  if (status === null) return null;
  const webcal = (u: string) => u.replace(/^https?:/, 'webcal:');
  return (
    <section className="card-form calendar-feed">
      <h3>Phone calendar &amp; widget</h3>
      <p className="muted small">
        Each link has its own key, so making one leaves the others working. A link is shown only when it's made: anyone
        with it can see the calendar, so keep it to yourself and make a new one if it gets out.
      </p>
      {LINKS.map(({ kind, title, about }) => {
        const url = made[kind];
        return (
          <div key={kind} className="feed-item">
            <div className="row wrap">
              <span className="grow"><b>{title}</b> <span className="muted small">{status[kind] ? '· set up' : '· not set up'}</span></span>
              {!url && (
                <button className={`btn ${status[kind] ? 'ghost' : ''}`} disabled={busy || (kind === 'widget' && !script)} onClick={() => void make(kind)}>
                  {status[kind] ? 'Make a new link' : 'Get a link'}
                </button>
              )}
            </div>
            <p className="muted small">{about}</p>
            {url && kind !== 'widget' && (
              <>
                <div className="row wrap">
                  <a className="btn primary" href={webcal(url)}>Subscribe on this iPhone</a>
                  <button className="btn" onClick={() => void copy(url, 'Link copied')}>Copy link</button>
                </div>
                <input className="feed-link" readOnly value={url} aria-label={`${title} link`} onFocus={(e) => e.target.select()} />
              </>
            )}
            {url && kind === 'widget' && script && (
              <>
                <div className="row wrap">
                  <button className="btn primary" onClick={() => void copy(script.replace('__GAPS_URL__', url), 'Script copied: paste it into Scriptable')}>Copy widget script</button>
                </div>
                <p className="muted small">
                  In Scriptable, tap +, paste and name it "Care gaps". Add a Scriptable widget, long-press it → Edit Widget →
                  Script: Care gaps (Widget Parameter: days ahead, e.g. 14).
                </p>
              </>
            )}
          </div>
        );
      })}
      {(made.calendar || made.gaps) && (
        <p className="muted small">
          On another phone, paste a link in Settings → Calendar → Accounts → Add Account → Other → Add Subscribed
          Calendar. Then in Settings → Calendar → Accounts → Fetch New Data, pick <b>Every 15 Minutes</b> so changes show up quickly.
        </p>
      )}
      {(status.calendar || status.gaps || status.widget) && (
        <div className="row wrap">
          <span className="muted small grow">Making a new link stops the old one of that kind working.</span>
          <button className="btn ghost" disabled={busy} onClick={() => void turnOff()}>Turn off all</button>
        </div>
      )}
    </section>
  );
}
