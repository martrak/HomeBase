import { useEffect, useState } from 'react';
import { api } from '../../api';
import { errorText, useApp } from '../../state';

/**
 * A calendar subscription for the phone's own Calendar app, so its widgets (on iPhone: Up Next, List) show the
 * household's events on the Home Screen. The link carries a key instead of a sign-in; only its hash is kept on the
 * server, so it's shown once, when it's made. A new link or turning it off stops the old one working.
 */
export function CalendarFeedSettings() {
  const app = useApp();
  const [active, setActive] = useState<boolean | null>(null);
  const [url, setUrl] = useState<string | null>(null);
  const [problemsUrl, setProblemsUrl] = useState<string | null>(null);
  const [widgetScript, setWidgetScript] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    api.calendarFeed().then((r) => setActive(r.active)).catch(() => {});
  }, []);

  const make = async () => {
    setBusy(true);
    try {
      const r = await api.makeCalendarFeed();
      setActive(true);
      setUrl(r.url ?? null);
      setProblemsUrl(r.problemsUrl ?? null);
      // Fetched now, so "Copy widget script" can copy within the tap (iOS won't after an await).
      if (r.gapsUrl) {
        const gaps = r.gapsUrl;
        fetch('/widgets/care-gaps.js').then((x) => x.ok ? x.text() : Promise.reject())
          .then((s) => setWidgetScript(s.replace('__GAPS_URL__', gaps))).catch(() => setWidgetScript(null));
      }
    } catch (e) { app.toast(errorText(e), 'error'); }
    finally { setBusy(false); }
  };

  const turnOff = async () => {
    setBusy(true);
    try {
      await api.removeCalendarFeed();
      setActive(false);
      setUrl(null);
      setProblemsUrl(null);
      setWidgetScript(null);
      app.toast('Calendar link turned off');
    } catch (e) { app.toast(errorText(e), 'error'); }
    finally { setBusy(false); }
  };

  const copy = async (link: string | null) => {
    if (!link) return;
    try { await navigator.clipboard.writeText(link); app.toast(link === widgetScript ? 'Script copied: paste it into Scriptable' : 'Link copied'); } catch { app.toast('Couldn\'t copy: select the link and copy it', 'error'); }
  };

  if (active === null) return null;
  const webcal = url?.replace(/^https?:/, 'webcal:');
  const problemsWebcal = problemsUrl?.replace(/^https?:/, 'webcal:');
  return (
    <section className="card-form calendar-feed">
      <h3>Phone calendar &amp; widget</h3>
      <p className="muted small">
        Subscribe to Homebase in your iPhone's Calendar app, then add a Calendar widget (Up Next or List) to the Home
        Screen: it shows today's events and keeps itself up to date.
      </p>
      {url ? (
        <>
          <div className="row wrap">
            <a className="btn primary" href={webcal}>Subscribe on this iPhone</a>
            <button className="btn" onClick={() => void copy(url)}>Copy link</button>
          </div>
          <input className="feed-link" readOnly value={url} aria-label="Calendar subscription link" onFocus={(e) => e.target.select()} />
          {problemsUrl && (
            <>
              <p className="muted small">
                <b>Childcare gaps:</b> a second calendar with only the open care and ride gaps for the next six weeks.
                It shows red in the widget, and a gap disappears once it's covered or marked fine.
              </p>
              <div className="row wrap">
                <a className="btn" href={problemsWebcal}>Subscribe to childcare gaps</a>
                <button className="btn ghost" onClick={() => void copy(problemsUrl)}>Copy link</button>
              </div>
              <input className="feed-link" readOnly value={problemsUrl} aria-label="Childcare gaps subscription link" onFocus={(e) => e.target.select()} />
            </>
          )}
          {widgetScript && (
            <>
              <p className="muted small">
                <b>Gaps widget:</b> for a Home Screen widget listing the gaps three weeks out, install the free
                Scriptable app, tap + there, paste this script and name it "Care gaps". Then add a Scriptable widget and
                choose that script (Widget Parameter: days ahead, e.g. 14).
              </p>
              <div className="row wrap">
                <button className="btn" onClick={() => void copy(widgetScript)}>Copy widget script</button>
              </div>
            </>
          )}
          <p className="muted small">
            These links are shown only now. On another phone, paste it in Settings → Calendar → Accounts → Add Account →
            Other → Add Subscribed Calendar. Then in Settings → Calendar → Accounts → Fetch New Data, pick
            <b> Every 15 Minutes</b> so changes show up quickly. Anyone with a link can see the calendar: keep them to
            yourself, and make new ones if they get out.
          </p>
        </>
      ) : (
        <div className="row wrap">
          <span className="grow">{active ? 'A link is set up' : 'Not set up'}</span>
          <button className={`btn ${active ? '' : 'primary'}`} disabled={busy} onClick={() => void make()}>
            {active ? 'Make a new link' : 'Get a subscription link'}
          </button>
        </div>
      )}
      {active && (
        <div className="row wrap">
          <span className="muted small grow">{url ? 'Making another link stops this one working.' : 'A new link stops the old one working.'}</span>
          <button className="btn ghost" disabled={busy} onClick={() => void turnOff()}>Turn off</button>
        </div>
      )}
    </section>
  );
}
