import { useEffect, useRef, useState } from 'react';
import QRCode from 'qrcode';
import { api, type Invite } from '../../api';
import { auth } from '../../auth';
import { ConfirmDelete } from '../Sheet';
import { CalendarFeedSettings } from './CalendarFeedSettings';
import { NotificationSettings } from './NotificationSettings';
import { readStartPage, writeStartPage, type StartPage } from '../../storage';
import { errorText, useApp } from '../../state';
import { shortDate } from '../../time';
import './AccountSettings.css';

type Sessions = Awaited<ReturnType<typeof api.sessions>>;
type People = Awaited<ReturnType<typeof api.people>>;

/** Who's signed in, their devices, joining another household with a code, and (for the owner) the household's people and invites. */
export function AccountSettings() {
  const app = useApp();
  const session = auth.session;
  const owner = session?.role === 'owner';
  const [startPage, setStartPage] = useState<StartPage>(readStartPage);
  const [sessions, setSessions] = useState<Sessions | null>(null);
  const [people, setPeople] = useState<People | null>(null);
  const [invite, setInvite] = useState<Invite | null>(null);
  const [code, setCode] = useState('');
  const [joining, setJoining] = useState(false);
  const [leaving, setLeaving] = useState(false);
  const [busy, setBusy] = useState(false);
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

  const newInvite = async (role: Invite['role']) => {
    try { setInvite(await api.createInvite(role)); load(); } catch (e) { app.toast(errorText(e), 'error'); }
  };

  // Leaving this household (not for its owner); the device goes to the next one.
  const leave = async () => {
    setBusy(true);
    try { auth.switchHousehold((await api.leaveHousehold()).householdId); }
    catch (e) { app.toast(errorText(e), 'error'); setBusy(false); setLeaving(false); }
  };

  // Joining another household with the code someone gave you; this device then switches to it.
  const join = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!code.trim()) return;
    setJoining(true);
    try {
      const joined = await api.joinHousehold(code.trim());
      if (joined.householdId === session?.householdId) { app.toast("You're already in this household"); setJoining(false); return; }
      auth.switchHousehold(joined.householdId);
    } catch (err) { app.toast(errorText(err), 'error'); setJoining(false); }
  };
  // "This is me": which calendar person this account is. The assistant uses it for "I", "me" and "my".
  const me = people?.people.find((p) => p.userId === session?.user.userId);
  const takenByOthers = new Set(people?.people.filter((p) => p.userId !== me?.userId && p.memberId).map((p) => p.memberId!) ?? []);
  const link = async (memberId: string) => {
    try { await api.linkMember(memberId || null); load(); app.toast(memberId ? 'Linked' : 'Unlinked'); } catch (e) { app.toast(errorText(e), 'error'); }
  };

  // The owner manages who's in the household.
  const [removing, setRemoving] = useState<number | null>(null);
  const remove = async (userId: number) => {
    setBusy(true);
    try { await api.removePerson(userId); app.toast('Removed'); load(); } catch (e) { app.toast(errorText(e), 'error'); }
    finally { setBusy(false); setRemoving(null); }
  };
  const setRole = async (userId: number, role: 'adult' | 'viewer') => {
    try { await api.setPersonRole(userId, role); load(); app.toast(role === 'viewer' ? 'Now view only' : 'Now an adult'); } catch (e) { app.toast(errorText(e), 'error'); }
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
        {people && !app.readOnly && (
          <label>This is me
            <select value={me?.memberId ?? ''} onChange={(e) => void link(e.target.value)}>
              <option value="">Not set</option>
              {app.boot.members.filter((m) => !takenByOthers.has(m.id)).map((m) => <option key={m.id} value={m.id}>{m.name}</option>)}
            </select>
            <span className="muted small">The assistant takes "I", "me" and "my" to mean this person.</span>
          </label>
        )}
        <label>
          Open on this device
          <select value={startPage} onChange={(e) => { const v = e.target.value as StartPage; setStartPage(v); writeStartPage(v); }}>
            <option value="agenda">Agenda</option>
            <option value="grid">Calendar grid</option>
            {!app.readOnly && <option value="assistant">Assistant</option>}
          </select>
        </label>
      </section>

      <NotificationSettings linked={!!me?.memberId} />
      <CalendarFeedSettings />

      {!owner && (
        <section className="card-form">
          <h3>Leave {app.boot.settings.householdName}</h3>
          <p className="muted small">You'll stop seeing this household's calendar. To come back you'd need a new invite.</p>
          <div className="row">
            <ConfirmDelete confirming={leaving} onConfirming={setLeaving} label="Leave this household" busy={busy}
              onDelete={() => void leave()} question={`Leave ${app.boot.settings.householdName}?`} />
          </div>
        </section>
      )}

      <section className="card-form">
        <h3>Join another household</h3>
        <p className="muted small">Got an invite code from another family? Type it here to add their household to this account. Switch between households from the name at the top left.</p>
        <form className="row join-code" onSubmit={(e) => void join(e)}>
          <input value={code} onChange={(e) => setCode(e.target.value)} placeholder="K7QM4-XPA2B" aria-label="Invite code"
            autoCapitalize="characters" autoComplete="off" spellCheck={false} maxLength={80} />
          <button className="btn primary" disabled={joining || !code.trim()}>{joining ? 'Joining…' : 'Join'}</button>
        </form>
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
          <div key={p.userId} className="row wrap person">
            <span className="grow">{p.name}</span>
            {owner && p.role !== 'owner' ? (
              <>
                <select value={p.role} aria-label={`What ${p.name} can do`} onChange={(e) => void setRole(p.userId, e.target.value as 'adult' | 'viewer')}>
                  <option value="adult">Adult</option>
                  <option value="viewer">View only</option>
                </select>
                <ConfirmDelete confirming={removing === p.userId} onConfirming={(v) => setRemoving(v ? p.userId : null)} label="Remove" busy={busy}
                  onDelete={() => void remove(p.userId)} question={`Remove ${p.name}?`} />
              </>
            ) : (
              <span className="muted small">{p.role === 'owner' ? 'Owner' : p.role === 'viewer' ? 'View only' : 'Adult'}</span>
            )}
          </div>
        ))}
        {owner && (people?.people.length ?? 0) > 1 && (
          <p className="muted small">Removing someone signs them out of this household at once. Their own account, and any other households it's in, stay.</p>
        )}
        {owner ? (
          <>
            <p className="muted small">
              An invite lets someone sign in with Google or Apple and join this household: as an adult, who can change
              anything, or to view only (grandparents, a sitter), who sees the calendar but can't change it or use the
              assistant. They can open the link, scan the QR code, or type the code in. Each invite is for one person: it
              works once, within 7 days.
            </p>
            <div className="row wrap">
              <button className="btn primary" onClick={() => void newInvite('adult')}>Invite an adult</button>
              <button className="btn" onClick={() => void newInvite('viewer')}>Invite to view only</button>
              {(people?.activeInvites ?? 0) > 0 && <button className="btn ghost" onClick={() => void revoke()}>Turn off invite links ({people!.activeInvites})</button>}
            </div>
            {invite && (
              <div className="invite">
                <div className="invite-code">
                  <span className="muted small">{invite.role === 'viewer' ? 'View-only invite code' : 'Invite code (adult)'}</span>
                  <strong>{invite.code}</strong>
                  <button className="btn small" onClick={() => void navigator.clipboard?.writeText(invite.code).then(() => app.toast('Code copied'))}>Copy code</button>
                </div>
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
