/**
 * Signing in. A sign-in (Google, Apple, or the dev sign-in on this PC) leaves a refresh-token cookie that only
 * /api/auth can read. The page swaps it for a 15-minute access token, kept here in memory only (never in storage),
 * and sends it with every API call. When it runs out, or a call comes back 401, it refreshes once.
 *
 * An account can be in several households. The one this device is looking at is remembered here (a per-device
 * choice, not a secret) and asked for on every refresh; the server checks the account is still in it.
 */
import { readStored, writeStored } from './storage';

const HOUSEHOLD_KEY = 'hb.household';
const chosenHousehold = () => readStored(HOUSEHOLD_KEY);

export interface Session {
  accessToken: string;
  expiresAt: string;
  userId: number;
  householdId: number;
  /** In this household: the owner, another adult, or someone who can only look. */
  role: 'owner' | 'adult' | 'viewer';
  user: { userId: number; name: string; email?: string | null };
}

export interface AuthConfig {
  google: boolean; apple: boolean; dev: boolean;
  /** Which copy of the app this is ("Dev", "Personal"); absent for the real thing. */
  environment?: string | null;
}

let session: Session | null = null;
let refreshing: Promise<Session | null> | null = null;
const listeners = new Set<(s: Session | null) => void>();

function setSession(next: Session | null) {
  session = next;
  listeners.forEach((fn) => fn(next));
}

export const auth = {
  get session() { return session; },

  onChange(fn: (s: Session | null) => void): () => void {
    listeners.add(fn);
    return () => { listeners.delete(fn); };
  },

  /** A valid access token, refreshing first if it's about to run out; null when signed out. */
  async token(): Promise<string | null> {
    if (session && Date.parse(session.expiresAt) - Date.now() > 60_000) return session.accessToken;
    return (await auth.refresh())?.accessToken ?? null;
  },

  /** Swaps the refresh cookie for a new access token. One at a time: parallel callers share the result. */
  refresh(): Promise<Session | null> {
    refreshing ??= (async () => {
      try {
        const want = chosenHousehold();
        const res = await fetch(`/api/auth/refresh${want ? `?household=${encodeURIComponent(want)}` : ''}`, { method: 'POST', credentials: 'same-origin' });
        setSession(res.ok ? ((await res.json()) as Session) : null);
      } catch {
        // Offline: keep what we have; the next call tries again.
      }
      return session;
    })().finally(() => { refreshing = null; });
    return refreshing;
  },

  config: async (): Promise<AuthConfig> => {
    const res = await fetch('/api/auth/config', { credentials: 'same-origin' });
    return res.ok ? res.json() : { google: false, apple: false, dev: false };
  },

  /** Starts a Google or Apple sign-in: the browser goes to the provider and comes back signed in. */
  start(provider: 'google' | 'apple', invite?: string | null) {
    const q = new URLSearchParams({ tz: Intl.DateTimeFormat().resolvedOptions().timeZone });
    if (invite) q.set('invite', invite);
    location.href = `/api/auth/${provider}/start?${q}`;
  },

  async devSignIn(): Promise<Session> {
    const want = chosenHousehold();
    const res = await fetch(`/api/auth/dev${want ? `?household=${encodeURIComponent(want)}` : ''}`, { method: 'POST', credentials: 'same-origin' });
    if (!res.ok) throw new Error(`Dev sign-in failed (${res.status}).`);
    const s = (await res.json()) as Session;
    setSession(s);
    return s;
  },

  async signOut() {
    try { await fetch('/api/auth/logout', { method: 'POST', credentials: 'same-origin' }); } finally { setSession(null); }
  },

  /** Remembers which household this device looks at, from the next refresh on. */
  chooseHousehold(householdId: number) { writeStored(HOUSEHOLD_KEY, String(householdId)); },

  /** Switches this device to another of the account's households. The page starts over, so nothing from the
   * last household (its data, its live updates, an open conversation) carries across. */
  switchHousehold(householdId: number) {
    auth.chooseHousehold(householdId);
    location.reload();
  },

  /** A call came back 401 even after refreshing: the session is over (signed out elsewhere, or removed). */
  expired() { setSession(null); },
};
