import { useEffect, useRef, useState } from 'react';
import QRCode from 'qrcode';
import { api } from '../../api';
import { auth } from '../../auth';
import { errorText, useApp } from '../../state';
import { shortDate } from '../../time';
import './AccountSettings.css';

type Sessions = Awaited<ReturnType<typeof api.sessions>>;
type People = Awaited<ReturnType<typeof api.people>>;

/** Who's signed in, their devices, and (for the owner) the household's people and invite links. */
export function AccountSettings() {
  const app = useApp();
  const session = auth.session;
  const owner = session?.role === 'owner';
  const [sessions, setSessions] = useState<Sessions | null>(null);
  const [people, setPeople] = useState<People | null>(null);
  const [invite, setInvite] = useState<{ url: string; expiresAt: string } | null>(null);
  const canvas = useRef<HTMLCanvasElement>(null);

  const load = () => {
    api.sessions().then(setSessions).catch((e) => app.toast(errorText(e), 'error'));
    api.people().then(setPeople).catch(() => {});
  };
  useEffect(load, []); // eslint-disable-line react-hooks/exhaustive-deps
  useEffect(() => {
    if (invite && canvas.current) void QRCode.toCanvas(canvas.current, invite.url, { width: 200, margin: 1 });
  }, [invite]);

  const endSession = async (id: string, current: boolean) => {
    try {
      if (current) { await auth.signOut(); return; }
      await api.endSession(id);
      load();
    } catch (e) { app.toast(errorText(e), 'error'); }
  };

  const newInvite = async () => {
    try { setInvite(await api.createInvite()); load(); } catch (e) { app.toast(errorText(e), 'error'); }
  };
  // "This is me": which calendar person this account is. The assistant uses it for "I", "me" and "my".
  const me = people?.people.find((p) => p.userId === session?.user.userId);
  const takenByOthers = new Set(people?.people.filter((p) => p.userId !== me?.userId && p.memberId).map((p) => p.memberId!) ?? []);
  const link = async (memberId: string) => {
    try { await api.linkMember(memberId || null); load(); app.toast(memberId ? 'Linked' : 'Unlinked'); } catch (e) { app.toast(errorText(e), 'error'); }
  };

  const revoke = async () => {
    try { await api.revokeInvites(); setInvite(null); load(); app.toast('Invite links turned off'); } catch (e) { app.toast(errorText(e), 'error'); }
  };

  return (
    <div className="account">
      <section className="card-form">
        <div className="row">
          <div className="grow">
            <strong>{session?.user.name}</strong>
            {session?.user.email && <div className="muted small">{session.user.email}</div>}
          </div>
          <button className="btn" onClick={() => void auth.signOut()}>Sign out</button>
        </div>
        {people && (
          <label>This is me
            <select value={me?.memberId ?? ''} onChange={(e) => void link(e.target.value)}>
              <option value="">Not set</option>
              {app.boot.members.filter((m) => !takenByOthers.has(m.id)).map((m) => <option key={m.id} value={m.id}>{m.name}</option>)}
            </select>
            <span className="muted small">The assistant takes "I", "me" and "my" to mean this person.</span>
          </label>
        )}
      </section>

      <section className="card-form">
        <h3>Signed-in devices</h3>
        {sessions === null && <p className="muted small">Loading…</p>}
        {sessions?.map((s) => (
          <div key={s.id} className="row device">
            <div className="grow">
              <div>{describeDevice(s.device)}{s.current && <span className="muted small"> · this device</span>}</div>
              <div className="muted small">Signed in {shortDate(s.signedInAtUtc)} · last used {shortDate(s.lastUsedAtUtc)}</div>
            </div>
            <button className="btn ghost small" onClick={() => void endSession(s.id, s.current)}>Sign out</button>
          </div>
        ))}
      </section>

      <section className="card-form">
        <h3>People who can sign in</h3>
        {people?.people.map((p) => (
          <div key={p.userId} className="row">
            <span className="grow">{p.name}</span>
            <span className="muted small">{p.role === 'owner' ? 'Owner' : 'Adult'}</span>
          </div>
        ))}
        {owner ? (
          <>
            <p className="muted small">An invite link lets someone sign in with Google or Apple and join this household as an adult. It works for 7 days, for anyone who has it.</p>
            <div className="row wrap">
              <button className="btn primary" onClick={() => void newInvite()}>New invite link</button>
              {(people?.activeInvites ?? 0) > 0 && <button className="btn ghost" onClick={() => void revoke()}>Turn off invite links ({people!.activeInvites})</button>}
            </div>
            {invite && (
              <div className="invite">
                <canvas ref={canvas} className="qr" />
                <div className="row">
                  <input readOnly value={invite.url} onFocus={(e) => e.currentTarget.select()} aria-label="Invite link" />
                  <button className="btn" onClick={() => void navigator.clipboard?.writeText(invite.url).then(() => app.toast('Link copied'))}>Copy</button>
                </div>
              </div>
            )}
          </>
        ) : (
          <p className="muted small">The household's owner can invite more people.</p>
        )}
      </section>
    </div>
  );
}

/** A short name for a browser's user agent: enough to tell devices apart. */
function describeDevice(ua?: string | null): string {
  if (!ua) return 'Unknown device';
  const os = /iPhone/.test(ua) ? 'iPhone' : /iPad/.test(ua) ? 'iPad' : /Android/.test(ua) ? 'Android' : /Windows/.test(ua) ? 'Windows' : /Mac OS X/.test(ua) ? 'Mac' : /Linux/.test(ua) ? 'Linux' : 'Device';
  const browser = /Edg\//.test(ua) ? 'Edge' : /Firefox\//.test(ua) ? 'Firefox' : /Chrome\//.test(ua) ? 'Chrome' : /Safari\//.test(ua) ? 'Safari' : 'browser';
  return `${browser} on ${os}`;
}
