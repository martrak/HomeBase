import { useEffect, useState } from 'react';
import { auth, type AuthConfig } from '../auth';
import './SignIn.css';

/**
 * The sign-in screen: Continue with Google or Apple, plus the dev sign-in when the host offers it (Development, on
 * this PC). An invite link (/?invite=…) or a typed invite code shows which household it joins, and the sign-in
 * then joins it.
 */
export function SignIn({ invite: linked, error, onSignedIn }: { invite: string | null; error: string | null; onSignedIn: () => void }) {
  const [config, setConfig] = useState<AuthConfig | null>(null);
  const [invite, setInvite] = useState<string | null>(linked);
  const [found, setFound] = useState<{ household: string; role: string } | null>(null);
  const [inviteProblem, setInviteProblem] = useState<string | null>(null);
  const [typing, setTyping] = useState(false);
  const [code, setCode] = useState('');
  const [busy, setBusy] = useState(false);
  const [devError, setDevError] = useState<string | null>(null);

  useEffect(() => { void auth.config().then(setConfig); }, []);

  const lookUp = async (token: string) => {
    setInviteProblem(null);
    try {
      const r = await fetch(`/api/invites/${encodeURIComponent(token)}`);
      const body = await r.json().catch(() => ({}));
      if (r.ok) { setFound({ household: body.household, role: body.role }); setInvite(token); setTyping(false); return; }
      setInviteProblem(body.error ?? "That invite has expired or isn't right.");
    } catch { setInviteProblem("Couldn't check the invite. Try again."); }
    setFound(null);
    setInvite(null);
  };
  useEffect(() => { if (linked) void lookUp(linked); }, [linked]);

  const dev = async () => {
    setBusy(true);
    try { await auth.devSignIn(); onSignedIn(); } catch (e) { setDevError(e instanceof Error ? e.message : String(e)); } finally { setBusy(false); }
  };

  const none = config && !config.google && !config.apple && !config.dev;
  return (
    <div className="signin">
      <h1>Family Playbook</h1>
      <p className="muted">The family calendar, with an assistant that helps plan it.</p>
      {invite && found && (
        <p className="signin-invite">
          Sign in to join <strong>{found.household}</strong>{found.role === 'viewer' && <> (view only)</>}.
        </p>
      )}
      {inviteProblem && <p className="error">{inviteProblem}</p>}
      {error && <p className="error">{error}</p>}
      {config === null && <p className="muted">Loading…</p>}
      <div className="signin-buttons">
        {config?.google && <button className="btn primary" onClick={() => auth.start('google', invite)}>Continue with Google</button>}
        {config?.apple && <button className="btn primary" onClick={() => auth.start('apple', invite)}>Continue with Apple</button>}
        {config?.dev && !invite && <button className="btn" disabled={busy} onClick={() => void dev()}>Dev sign-in (this PC)</button>}
      </div>
      {devError && <p className="error">{devError}</p>}
      {!invite && !typing && config && !none && (
        <button className="link small" onClick={() => setTyping(true)}>Have an invite code?</button>
      )}
      {typing && (
        <form className="signin-code" onSubmit={(e) => { e.preventDefault(); if (code.trim()) void lookUp(code.trim()); }}>
          <input autoFocus value={code} onChange={(e) => setCode(e.target.value)} placeholder="K7QM4-XPA2B" aria-label="Invite code"
            autoCapitalize="characters" autoComplete="off" spellCheck={false} maxLength={80} />
          <button className="btn" disabled={!code.trim()}>Use code</button>
        </form>
      )}
      {none && <p className="muted small">Sign-in isn't set up on this server yet: add the Google or Apple settings (see the README).</p>}
    </div>
  );
}
