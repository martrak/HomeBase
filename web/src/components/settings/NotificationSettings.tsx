import { useEffect, useState } from 'react';
import { api, type PushSettings } from '../../api';
import { errorText, useApp } from '../../state';

const isIos = () => /iPhone|iPad|iPod/.test(navigator.userAgent) || (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1);
const isStandalone = () => window.matchMedia('(display-mode: standalone)').matches || (navigator as { standalone?: boolean }).standalone === true;
const supported = () => 'serviceWorker' in navigator && 'PushManager' in window && 'Notification' in window;

function keyBytes(base64url: string): Uint8Array<ArrayBuffer> {
  const b64 = base64url.replace(/-/g, '+').replace(/_/g, '/').padEnd(Math.ceil(base64url.length / 4) * 4, '=');
  const raw = atob(b64);
  const out = new Uint8Array(new ArrayBuffer(raw.length));
  for (let i = 0; i < raw.length; i++) out[i] = raw.charCodeAt(i);
  return out;
}

const b64url = (buf: ArrayBuffer | null) => {
  if (!buf) return '';
  let s = '';
  for (const b of new Uint8Array(buf)) s += String.fromCharCode(b);
  return btoa(s).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
};

/**
 * Push notifications for this person: turned on per device (on iPhone only from the Home Screen app), then a
 * morning summary of today, a reminder before leave-by time and the reminders set on events, sent by the server.
 */
export function NotificationSettings({ linked }: { linked: boolean }) {
  const app = useApp();
  const [settings, setSettings] = useState<PushSettings | null>(null);
  const [subscription, setSubscription] = useState<PushSubscription | null>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    api.pushSettings().then(setSettings).catch(() => {});
    if (supported()) void navigator.serviceWorker.ready.then((r) => r.pushManager.getSubscription()).then(setSubscription).catch(() => {});
  }, []);

  const turnOn = async () => {
    if (!settings) return;
    setBusy(true);
    try {
      // Asked from the tap itself: iOS only allows the permission prompt from a user gesture.
      const permission = await Notification.requestPermission();
      if (permission !== 'granted') {
        app.toast(permission === 'denied' ? 'Notifications are blocked for Homebase. Allow them in the phone\'s Settings, then try again.' : 'Notifications not turned on', 'error');
        return;
      }
      const reg = await navigator.serviceWorker.ready;
      const sub = await reg.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: keyBytes(settings.publicKey) });
      setSettings(await api.pushSubscribe({ endpoint: sub.endpoint, p256dh: b64url(sub.getKey('p256dh')), auth: b64url(sub.getKey('auth')) }));
      setSubscription(sub);
      app.toast('Notifications on for this device');
    } catch (e) { app.toast(errorText(e), 'error'); }
    finally { setBusy(false); }
  };

  const turnOff = async () => {
    if (!subscription) return;
    setBusy(true);
    try {
      await api.pushUnsubscribe(subscription.endpoint);
      await subscription.unsubscribe();
      setSubscription(null);
      setSettings(await api.pushSettings());
      app.toast('Notifications off for this device');
    } catch (e) { app.toast(errorText(e), 'error'); }
    finally { setBusy(false); }
  };

  const save = async (p: { morningAt: string | null; leaveMinutes: number | null }) => {
    try { setSettings(await api.pushPrefs(p)); } catch (e) { app.toast(errorText(e), 'error'); }
  };

  const test = async () => {
    try {
      const { sent } = await api.pushTest();
      app.toast(sent ? `Sent to ${sent} device${sent === 1 ? '' : 's'}` : 'No device got it. Turn notifications off and on again here.', sent ? 'ok' : 'error');
    } catch (e) { app.toast(errorText(e), 'error'); }
  };

  if (!settings) return null;
  // The server leaves out what's off (null), so a missing value means off.
  const prefs = { morningAt: settings.morningAt ?? null, leaveMinutes: settings.leaveMinutes ?? null };

  return (
    <section className="card-form notifications">
      <h3>Notifications</h3>
      {!supported() ? (
        isIos() && !isStandalone() ? (
          <p className="muted small">
            On iPhone, notifications only work from the Home Screen app: in Safari tap <b>Share</b>, then <b>Add to Home
            Screen</b>. Open Homebase from the new icon and come back here.
          </p>
        ) : (
          <p className="muted small">This browser can't show notifications.</p>
        )
      ) : (
        <>
          <div className="row wrap">
            <span className="grow">
              {subscription ? 'On for this device' : 'Off for this device'}
              {settings.devices > 0 && <span className="muted small"> · {settings.devices} device{settings.devices === 1 ? '' : 's'} in all</span>}
            </span>
            {subscription
              ? <button className="btn" disabled={busy} onClick={() => void turnOff()}>Turn off here</button>
              : <button className="btn primary" disabled={busy} onClick={() => void turnOn()}>Turn on for this device</button>}
            {settings.devices > 0 && <button className="btn ghost" onClick={() => void test()}>Send a test</button>}
          </div>
        </>
      )}
      {settings.devices > 0 && (
        <>
          <label className="check">
            <input type="checkbox" checked={prefs.morningAt !== null} onChange={(e) => void save({ ...prefs, morningAt: e.target.checked ? '07:00' : null })} />
            Morning summary of today at
            <input type="time" value={prefs.morningAt ?? '07:00'} disabled={prefs.morningAt === null} aria-label="Morning summary time"
              onChange={(e) => e.target.value && void save({ ...prefs, morningAt: e.target.value })} />
          </label>
          <label className="check">
            <input type="checkbox" checked={prefs.leaveMinutes !== null} disabled={!linked} onChange={(e) => void save({ ...prefs, leaveMinutes: e.target.checked ? 15 : null })} />
            Remind me
            <select value={prefs.leaveMinutes ?? 15} disabled={!linked || prefs.leaveMinutes === null} aria-label="Minutes before leave time"
              onChange={(e) => void save({ ...prefs, leaveMinutes: Number(e.target.value) })}>
              {[5, 10, 15, 20, 30, 45, 60].map((m) => <option key={m} value={m}>{m} min</option>)}
            </select>
            before it's time to leave
          </label>
          <p className="muted small">
            {linked
              ? 'The summary covers your day and the kids\'. Leave reminders are for events you\'re in or driving that have travel time.'
              : 'Set "This is me" above for leave reminders. Until then the summary covers everyone.'}
            {' '}Reminders set on an event ("Remind me" in the event) come as well, for events you're in or drive, and for the kids' events.
            {' '}They come from this PC, so they're late or skipped while it's asleep.
          </p>
        </>
      )}
    </section>
  );
}
