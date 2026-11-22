import { useEffect, useState } from 'react';
import { auth, type AuthConfig } from '../auth';
import './SignIn.css';

/**
 * What the sign-in screen says when a sign-in came back with ?signin_error=. The host sends only one of these
 * words, never text of its own, so a crafted link can't put its words on this screen.
 */
const signInErrors: Record<string, string> = {
  expired: 'The sign-in took too long or was started in another tab. Try again.',
  cancelled: 'The sign-in was cancelled.',
  provider: "Google or Apple didn't accept the sign-in. Try again.",
  check: "The sign-in couldn't be checked. Try again.",
  identity: "The sign-in didn't say who you are. Try again.",
  invite: "That invite has expired, has already been used, or isn't right. Ask for a new one.",
  disabled: 'This account is disabled.',
  mock_domain: 'The stand-in sign-in only takes @getfamilyplaybook.com addresses.',
};

/**
 * The sign-in screen: Continue with Google or Apple, plus the dev sign-in when the host offers it (Development, on
 * this PC). An invite link (/?invite=…) or a typed invite code shows which household it joins, and the sign-in
 * then joins it; it can be turned down. Starting a new household (a first sign-in without an invite) needs the
 * server's sign-up code.
 */
export function SignIn({ invite: linked, error, onSignedIn, onDecline }: {
  invite: string | null;
  error: string | null;
  onSignedIn: () => void;
  onDecline: () => void;
}) {
  const [config, setConfig] = useState<AuthConfig | null>(null);
  const [invite, setInvite] = useState<string | null>(linked);
  const [found, setFound] = useState<{ household: string; role: string } | null>(null);
  const [inviteProblem, setInviteProblem] = useState<string | null>(null);
  const [typing, setTyping] = useState(false);
  const [code, setCode] = useState('');
  const [signupOpen, setSignupOpen] = useState(error === 'signup');
  const [signup, setSignup] = useState('');
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);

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

  const decline = () => {
    setInvite(null);
    setFound(null);
    onDecline();
  };

  const start = async (provider: 'google' | 'apple') => {
    setBusy(true);
    setProblem(null);
    try { await auth.start(provider, invite, invite ? null : signup); } catch (e) { setProblem(e instanceof Error ? e.message : String(e)); setBusy(false); }
  };

  const dev = async () => {
    setBusy(true);
    try { await auth.devSignIn(); onSignedIn(); } catch (e) { setProblem(e instanceof Error ? e.message : String(e)); } finally { setBusy(false); }
  };

  const errorText = error === 'signup'
    ? config?.signup === 'closed'
      ? "New households can't be started here. Ask someone in your family for an invite."
      : 'To start a new household, enter the sign-up code. To join a household that already exists, ask for an invite.'
    : error ? signInErrors[error] ?? "The sign-in didn't work. Try again." : null;
  const askSignup = config?.signup === 'code' && !invite;
  const none = config && !config.google && !config.apple && !config.dev;
  return (
    <div className="signin">
      <h1>Family Playbook</h1>
      <p className="muted">The family calendar, with an assistant that helps plan it.</p>
      {invite && found && (
        <div className="signin-invite">
          <p>You've been invited to join <strong>{found.household}</strong>{found.role === 'viewer' && <> (view only)</>}.</p>
          <p className="muted small">Signing in joins this household. Go ahead only if you know who sent the invite.</p>
          <button className="link small" onClick={decline}>Don't join</button>
        </div>
      )}
      {inviteProblem && <p className="error">{inviteProblem}</p>}
      {errorText && <p className="error">{errorText}</p>}
      {config === null && <p className="muted">Loading…</p>}
      <div className="signin-buttons">
        {config?.google && <button className="btn primary" disabled={busy} onClick={() => void start('google')}>{invite && found ? 'Join with Google' : 'Continue with Google'}</button>}
        {config?.apple && <button className="btn primary" disabled={busy} onClick={() => void start('apple')}>{invite && found ? 'Join with Apple' : 'Continue with Apple'}</button>}
        {config?.dev && !invite && <button className="btn" disabled={busy} onClick={() => void dev()}>Dev sign-in (this PC)</button>}
      </div>
      {problem && <p className="error">{problem}</p>}
      {askSignup && !signupOpen && (
        <button className="link small" onClick={() => setSignupOpen(true)}>Starting a new household?</button>
      )}
      {askSignup && signupOpen && (
        <label className="signin-signup">
          Sign-up code
          <input type="password" value={signup} onChange={(e) => setSignup(e.target.value)} autoComplete="off" spellCheck={false} maxLength={200} />
          <span className="muted small">Only needed the first time, to start a household. Then continue with Google or Apple.</span>
        </label>
      )}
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
