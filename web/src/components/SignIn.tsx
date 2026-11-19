import { useEffect, useState } from 'react';
import { auth, type AuthConfig } from '../auth';
import './SignIn.css';

/**
 * The sign-in screen: Continue with Google or Apple, plus the dev sign-in when the host offers it (Development, on
 * this PC). An invite link (/?invite=…) shows which household it joins.
 */
export function SignIn({ invite, error, onSignedIn }: { invite: string | null; error: string | null; onSignedIn: () => void }) {
  const [config, setConfig] = useState<AuthConfig | null>(null);
  const [household, setHousehold] = useState<string | null>(null);
  const [inviteProblem, setInviteProblem] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [devError, setDevError] = useState<string | null>(null);

  useEffect(() => { void auth.config().then(setConfig); }, []);
  useEffect(() => {
    if (!invite) return;
    fetch(`/api/invites/${encodeURIComponent(invite)}`)
      .then(async (r) => {
        const body = await r.json().catch(() => ({}));
        if (r.ok) setHousehold(body.household); else setInviteProblem(body.error ?? 'This invite link has expired.');
      })
      .catch(() => {});
  }, [invite]);

  const dev = async () => {
    setBusy(true);
    try { await auth.devSignIn(); onSignedIn(); } catch (e) { setDevError(e instanceof Error ? e.message : String(e)); } finally { setBusy(false); }
  };

  const none = config && !config.google && !config.apple && !config.dev;
  return (
    <div className="signin">
      <h1>Family Playbook</h1>
      <p className="muted">The family calendar, with an assistant that helps plan it.</p>
      {invite && household && <p className="signin-invite">Sign in to join <strong>{household}</strong>.</p>}
      {inviteProblem && <p className="error">{inviteProblem}</p>}
      {error && <p className="error">{error}</p>}
      {config === null && <p className="muted">Loading…</p>}
      <div className="signin-buttons">
        {config?.google && <button className="btn primary" onClick={() => auth.start('google', invite)}>Continue with Google</button>}
        {config?.apple && <button className="btn primary" onClick={() => auth.start('apple', invite)}>Continue with Apple</button>}
        {config?.dev && !invite && <button className="btn" disabled={busy} onClick={() => void dev()}>Dev sign-in (this PC)</button>}
      </div>
      {devError && <p className="error">{devError}</p>}
      {none && <p className="muted small">Sign-in isn't set up on this server yet: add the Google or Apple settings (see the README).</p>}
    </div>
  );
}
