import { useLayoutEffect, useRef, useState } from 'react';
import type { Proposal } from '../api';
import { arrivedProposals, useChat, type Reply } from '../assistant/apiChat';
import { ProposalCard, useReview, type Review } from './ProposalCard';
import './ProposalTray.css';

/**
 * Pending proposals, above the conversation (not in it), newest on top. A proposal arriving live slides in from the
 * top; one that's accepted or rejected closes up. Writing to Claude instead of accepting rejects the proposals this
 * chat had waiting: their cards hold, dimmed, until the reply shows what replaces them. A follow-up proposal takes
 * a held card's place (the old one fades out as the card resizes to the new one fading in); a held card nothing
 * replaces closes once the reply is done.
 */

type Phase = 'in' | 'steady' | 'held' | 'morph' | 'out';
interface Slot { key: string; p: Proposal; next?: Proposal; phase: Phase }

const OPEN_MS = 380;
const CLOSE_MS = 320;
const MORPH_MS = 460;
/** Proposals whose slide-in has played in this page, so a remount doesn't play it again. */
const opened = new Set<string>();
const reduced = () => window.matchMedia('(prefers-reduced-motion: reduce)').matches;

/** Works out the cards to show from the last ones shown, the proposal list and the reply under way. */
function reconcile(prev: Slot[], proposals: Proposal[], reply: Reply | null): Slot[] {
  const byId = new Map(proposals.map((p) => [p.id, p]));
  const replied = new Set(reply?.held ?? []);
  // Held until the reply is done and every proposal it made has shown up in the list (or the pairing below is missed).
  const holding = !!reply && !(reply.done && reply.arrived.every((id) => byId.has(id)));
  const slots = prev.map((s) => ({ ...s }));
  const live = (s: Slot) => s.phase !== 'out' && s.phase !== 'morph';
  const claimed = new Set(slots.flatMap((s) => [s.p.id, s.next?.id].filter((x): x is string => !!x)));

  // Follow-ups: each proposal the reply made takes the place of the next card the reply answered, top to bottom.
  for (const id of reply?.arrived ?? []) {
    const p = byId.get(id);
    if (!p || p.status !== 'pending' || claimed.has(id)) continue;
    const s = slots.find((x) => live(x) && replied.has(x.p.id));
    if (!s) break;
    s.next = p;
    s.phase = 'morph';
    claimed.add(id);
  }

  for (const s of slots) {
    if (!live(s)) continue;
    const latest = byId.get(s.p.id);
    if (holding && replied.has(s.p.id)) s.phase = 'held';
    else if (latest?.status === 'pending') { s.p = latest; if (s.phase === 'held') s.phase = 'steady'; }
    else s.phase = 'out';
  }

  // New ones go on top, oldest first so the newest ends up highest.
  const fresh = proposals.filter((p) => p.status === 'pending' && !claimed.has(p.id)).sort((a, b) => a.createdAt.localeCompare(b.createdAt));
  for (const p of fresh) slots.unshift({ key: p.id, p, phase: arrivedProposals.has(p.id) && !opened.has(p.id) ? 'in' : 'steady' });
  return slots;
}

export function ProposalTray({ proposals }: { proposals: Proposal[] }) {
  const { reply } = useChat();
  const { busy, review } = useReview();
  const [slots, setSlots] = useState<Slot[]>(() => reconcile([], proposals, null));
  const [seen, setSeen] = useState({ proposals, reply });

  // Re-work the cards whenever the list or the reply changes (state derived from props, kept between renders).
  if (seen.proposals !== proposals || seen.reply !== reply) {
    setSeen({ proposals, reply });
    setSlots((prev) => reconcile(prev, proposals, reply));
  }

  const remove = (key: string) => setSlots((prev) => prev.filter((s) => s.key !== key));
  const settle = (key: string) => setSlots((prev) => prev.map((s) => (s.key === key && s.next ? { ...s, p: s.next, next: undefined, phase: 'steady' } : s)));

  const tray = useRef<HTMLDivElement>(null);
  useKeepInView(tray, slots.length > 0);

  const open = slots.filter((s) => s.phase === 'in' || s.phase === 'steady').map((s) => s.p.id);
  if (slots.length === 0) return null;
  return (
    <div className="proposal-tray" ref={tray} aria-label="Proposals waiting for you">
      {open.length > 1 && (
        <div className="pending-bar">
          <span>{open.length} waiting for you</span>
          <span className="spacer" />
          <button className="btn small" disabled={busy} onClick={() => void review(open, [])}>Accept all</button>
          <button className="btn small ghost" disabled={busy} onClick={() => void review([], open)}>Reject all</button>
        </div>
      )}
      {slots.map((s) => <TrayCard key={s.key} slot={s} busy={busy} review={review} onGone={() => remove(s.key)} onSettled={() => settle(s.key)} />)}
    </div>
  );
}

function TrayCard({ slot, busy, review, onGone, onSettled }: { slot: Slot; busy: boolean; review: Review; onGone: () => void; onSettled: () => void }) {
  const box = useRef<HTMLDivElement>(null);
  const oldEl = useRef<HTMLDivElement>(null);
  const newEl = useRef<HTMLDivElement>(null);
  const { phase } = slot;

  useLayoutEffect(() => {
    const el = box.current;
    if (!el) return;
    const ms = reduced() ? 0 : undefined;
    if (phase === 'in') {
      opened.add(slot.p.id);
      // Slides down from above the tray, pushing the cards below it down as it opens.
      const h = el.offsetHeight;
      const a = el.animate([{ height: '0px', overflow: 'hidden' }, { height: `${h}px`, overflow: 'hidden' }], { duration: ms ?? OPEN_MS, easing: 'cubic-bezier(0.2, 0.8, 0.2, 1)' });
      newEl.current?.animate([{ transform: 'translateY(-100%)', opacity: 0 }, { transform: 'none', opacity: 1 }], { duration: ms ?? OPEN_MS, easing: 'cubic-bezier(0.2, 0.8, 0.2, 1)' });
      return () => a.cancel();
    }
    if (phase === 'out') {
      const a = el.animate([{ height: `${el.offsetHeight}px`, opacity: 1, overflow: 'hidden' }, { height: '0px', opacity: 0, overflow: 'hidden' }], { duration: ms ?? CLOSE_MS, easing: 'cubic-bezier(0.55, 0, 0.45, 1)', fill: 'forwards' });
      a.onfinish = onGone;
      return () => a.cancel();
    }
    if (phase === 'morph') {
      // Both are laid out now: the old one over the top (absolute), the new one in the flow.
      const from = oldEl.current?.offsetHeight ?? el.offsetHeight;
      const to = newEl.current?.offsetHeight ?? el.offsetHeight;
      const d = ms ?? MORPH_MS;
      const a = el.animate([{ height: `${from}px`, overflow: 'hidden' }, { height: `${to}px`, overflow: 'hidden' }], { duration: d, easing: 'cubic-bezier(0.4, 0, 0.2, 1)' });
      oldEl.current?.animate([{ opacity: 1 }, { opacity: 0 }], { duration: d * 0.5, easing: 'ease-in', fill: 'forwards' });
      newEl.current?.animate([{ opacity: 0 }, { opacity: 1 }], { duration: d * 0.55, delay: d * 0.45, easing: 'ease-out', fill: 'backwards' });
      a.onfinish = onSettled;
      return () => a.cancel();
    }
  }, [phase]); // eslint-disable-line react-hooks/exhaustive-deps

  const inert = phase !== 'in' && phase !== 'steady';
  const shown = phase === 'morph' ? slot.next! : slot.p;
  return (
    <div ref={box} className={`tray-card ${phase}`}>
      {phase === 'morph' && <div ref={oldEl} className="tray-card-old" aria-hidden><ProposalCard p={slot.p} busy review={noop} inChat /><HeldNote /></div>}
      <div ref={newEl} className="tray-card-body" aria-hidden={phase === 'out' || undefined}>
        <ProposalCard p={shown} busy={busy || inert} review={review} inChat />
        {phase === 'held' && <HeldNote />}
      </div>
    </div>
  );
}

/** Roughly the iPhone keyboard's own slide, so the tray moves in step with the page panning. */
const KEYBOARD_MS = 300;
const KEYBOARD_EASE = 'cubic-bezier(0.38, 0.7, 0.125, 1)';
/** The shift seen the last time the keyboard was open, per screen size (so per orientation). */
const shiftKey = () => `hb.trayShift.${window.innerWidth}x${window.innerHeight}`;

/**
 * With the on-screen keyboard open (iPhone, iPad), the browser pans the page up so the text box shows, and the tray at
 * the top of the pane would go out of view. This moves the tray down to the top of what's visible, over the
 * conversation, and keeps it short enough to leave room for the chat; it goes back when the keyboard closes.
 *
 * The browser only reports the pan once the keyboard is up, so waiting for it would leave the tray riding up with the
 * page and then snapping down. Instead, tapping into the message box starts the move at once, by the shift seen the last
 * time the keyboard opened on this screen size: the tray slides down as the page pans up, so it seems to stay where it
 * is. The real position corrects it after. Where the page never pans (desktop, Android), no shift is ever seen or kept.
 */
function useKeepInView(ref: React.RefObject<HTMLDivElement | null>, active: boolean) {
  useLayoutEffect(() => {
    const vv = window.visualViewport;
    const el = ref.current;
    if (!vv || !el || !active) return;
    let frame = 0;
    let settleTimer = 0;
    let settling = false; // a predicted move is playing: the pan's in-between positions would only fight it
    let current = 0;

    const apply = (shift: number, ms: number) => {
      if (Math.abs(shift - current) < 1) return;
      current = shift;
      el.style.transition = ms ? `transform ${ms}ms ${KEYBOARD_EASE}` : '';
      el.style.transform = shift ? `translateY(${shift}px)` : '';
      el.style.maxHeight = shift ? `${Math.round(vv.height * 0.5)}px` : '';
      el.classList.toggle('floating', shift > 0);
    };
    /** The real shift: how far the top of what's visible is below where the tray sits (its parent doesn't move). */
    const measure = () => Math.max(0, Math.round(vv.pageTop - (el.parentElement!.getBoundingClientRect().top + window.scrollY)));
    const place = () => {
      frame = 0;
      if (settling) return;
      const shift = measure();
      if (shift > 0) localStorage.setItem(shiftKey(), String(shift));
      apply(shift, 150);
    };
    const schedule = () => { if (!frame) frame = requestAnimationFrame(place); };
    /** Move now by the expected amount, then let the real position take over once the keyboard has settled. */
    const predict = (shift: number) => {
      settling = true;
      apply(shift, KEYBOARD_MS);
      clearTimeout(settleTimer);
      settleTimer = window.setTimeout(() => { settling = false; place(); }, KEYBOARD_MS + 150);
    };
    const inComposer = (e: FocusEvent) => e.target instanceof HTMLElement && !!e.target.closest('.composer') && e.target.matches('textarea, input');
    const onFocusIn = (e: FocusEvent) => {
      if (!inComposer(e)) return;
      const known = Number(localStorage.getItem(shiftKey()));
      if (known > 0) predict(known);
    };
    // Sending moves focus off the box for a moment before handing it back: only a real leave moves the tray back up.
    let leaveTimer = 0;
    const onFocusOut = (e: FocusEvent) => {
      if (!inComposer(e) || current === 0) return;
      clearTimeout(leaveTimer);
      leaveTimer = window.setTimeout(() => { if (!document.activeElement?.closest('.composer')) predict(0); }, 60);
    };

    place();
    vv.addEventListener('resize', schedule);
    vv.addEventListener('scroll', schedule);
    window.addEventListener('scroll', schedule, { passive: true });
    document.addEventListener('focusin', onFocusIn);
    document.addEventListener('focusout', onFocusOut);
    return () => {
      cancelAnimationFrame(frame);
      clearTimeout(settleTimer);
      clearTimeout(leaveTimer);
      vv.removeEventListener('resize', schedule);
      vv.removeEventListener('scroll', schedule);
      window.removeEventListener('scroll', schedule);
      document.removeEventListener('focusin', onFocusIn);
      document.removeEventListener('focusout', onFocusOut);
      el.style.transition = el.style.transform = el.style.maxHeight = '';
      el.classList.remove('floating');
    };
  }, [ref, active]);
}

const noop: Review = async () => {};

const HeldNote = () => <div className="tray-held-note">Rejected: you replied instead. Waiting for what Claude proposes next…</div>;
