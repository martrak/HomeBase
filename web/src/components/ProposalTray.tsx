import { Undo2 } from 'lucide-react';
import { useEffect, useLayoutEffect, useRef, useState } from 'react';
import { api, type Proposal } from '../api';
import { apiChat, arrivedProposals, useChat, type Reply } from '../assistant/apiChat';
import { errorText, useApp } from '../state';
import { ProposalCard, useReview, type Review, type Revert } from './ProposalCard';
import './ProposalTray.css';

/**
 * Pending proposals, under the conversation (not in it) and just above the message box, newest at the bottom. A
 * proposal arriving live slides up from the bottom; one that's accepted or rejected closes up. Writing to Claude
 * instead of accepting rejects the proposals this chat had waiting: their cards hold, dimmed, until the reply shows
 * what replaces them. A follow-up proposal takes a held card's place (the old one fades out as the card resizes to the
 * new one fading in); a held card nothing replaces closes once the reply is done.
 *
 * An accepted card closes as an "Added" note opens at the bottom of the conversation, just above it, with prompts for
 * adding more detail (apiChat.accepted).
 *
 * Auto mode: a change Claude made is applied at once and its card slides in the same way, marked done, with Revert.
 * It stays until the user writes again, when it closes into an "Added" note (apiChat settles it). Revert crossfades
 * the card into a "Reverted" strip, which closes after a moment.
 */

type Phase = 'in' | 'steady' | 'held' | 'morph' | 'reverted' | 'out';
interface Slot { key: string; p: Proposal; next?: Proposal; phase: Phase }

const accepted = (p: Proposal) => p.status === 'accepted' || p.status === 'auto_accepted';

const OPEN_MS = 380;
const CLOSE_MS = 320;
const MORPH_MS = 460;
/** How long the "Reverted" strip shows before it closes. */
const REVERTED_HOLD_MS = 1400;
/** Proposals whose slide-in has played in this page, so a remount doesn't play it again. */
const opened = new Set<string>();
/** Proposals seen waiting in this page, and those already announced as accepted in the chat. */
const seenPending = new Set<string>();
const announced = new Set<string>();
const reduced = () => window.matchMedia('(prefers-reduced-motion: reduce)').matches;

/**
 * Works out the cards to show from the last ones shown, the proposal list, the reply under way and the applied cards
 * the chat still shows (`applied`).
 */
function reconcile(prev: Slot[], proposals: Proposal[], reply: Reply | null, applied: Set<string>): Slot[] {
  const byId = new Map(proposals.map((p) => [p.id, p]));
  const showing = (p: Proposal) => p.status === 'pending' || (p.status === 'applied' && applied.has(p.id));
  const replied = new Set(reply?.held ?? []);
  // Held until the reply is done and every proposal it made has shown up in the list (or the pairing below is missed).
  const holding = !!reply && !(reply.done && reply.arrived.every((id) => byId.has(id)));
  const slots = prev.map((s) => ({ ...s }));
  const live = (s: Slot) => s.phase !== 'out' && s.phase !== 'morph' && s.phase !== 'reverted';
  const claimed = new Set(slots.flatMap((s) => [s.p.id, s.next?.id].filter((x): x is string => !!x)));

  // Follow-ups: each proposal the reply made takes the place of the next card the reply answered, top to bottom.
  for (const id of reply?.arrived ?? []) {
    const p = byId.get(id);
    if (!p || !showing(p) || claimed.has(id)) continue;
    const s = slots.find((x) => live(x) && replied.has(x.p.id) && byId.get(x.p.id)?.status !== 'accepted');
    if (!s) break;
    s.next = p;
    s.phase = 'morph';
    claimed.add(id);
  }

  for (const s of slots) {
    if (!live(s)) continue;
    const latest = byId.get(s.p.id);
    if (holding && replied.has(s.p.id) && latest?.status !== 'accepted') s.phase = 'held';
    else if (latest && showing(latest)) { s.p = latest; if (s.phase === 'held') s.phase = 'steady'; }
    else if (latest?.status === 'reverted' && s.p.status === 'applied') { s.next = latest; s.phase = 'reverted'; }
    else s.phase = 'out';
  }

  // New ones go at the bottom, oldest first so the newest ends up lowest, next to the message box.
  const fresh = proposals.filter((p) => showing(p) && !claimed.has(p.id)).sort((a, b) => a.createdAt.localeCompare(b.createdAt));
  for (const p of fresh) slots.push({ key: p.id, p, phase: arrivedProposals.has(p.id) && !opened.has(p.id) ? 'in' : 'steady' });
  return slots;
}

/** Undo an applied change (from its card or its note); Claude hears about it (and asks what to change), as after a Reject. */
export function useRevert(patch: (p: Proposal) => void): { reverting: boolean; revert: Revert } {
  const app = useApp();
  const [reverting, setReverting] = useState(false);
  const revert: Revert = async (p) => {
    setReverting(true);
    try {
      const r = await api.revertProposal(p.id);
      patch(r.proposal);
      apiChat.notify(r.notice);
    } catch (e) {
      app.toast(errorText(e), 'error');
    } finally {
      setReverting(false);
    }
  };
  return { reverting, revert };
}

export function ProposalTray({ proposals, applied, patch }: { proposals: Proposal[]; applied: Set<string>; patch: (p: Proposal) => void }) {
  const { reply } = useChat();
  const { busy: reviewing, review } = useReview();
  const { reverting, revert } = useRevert(patch);
  const busy = reviewing || reverting;
  const [slots, setSlots] = useState<Slot[]>(() => reconcile([], proposals, null, applied));
  const [seen, setSeen] = useState({ proposals, reply, applied });

  // Re-work the cards whenever the list, the reply or the applied set changes (state derived from props, kept between renders).
  if (seen.proposals !== proposals || seen.reply !== reply || seen.applied !== applied) {
    setSeen({ proposals, reply, applied });
    setSlots((prev) => reconcile(prev, proposals, reply, applied));
  }

  // One that was waiting here and is now accepted: its "Added" note goes in the chat as its card closes.
  useEffect(() => {
    for (const p of proposals) {
      if (p.status === 'pending') seenPending.add(p.id);
      else if (accepted(p) && seenPending.has(p.id) && !announced.has(p.id)) {
        announced.add(p.id);
        apiChat.accepted(p);
      }
    }
  }, [proposals]);

  const remove = (key: string) => setSlots((prev) => prev.filter((s) => s.key !== key));
  const settle = (key: string) => setSlots((prev) => prev.map((s) => (s.key === key && s.next ? { ...s, p: s.next, next: undefined, phase: 'steady' } : s)));
  const close = (key: string) => setSlots((prev) => prev.map((s) => (s.key === key ? { ...s, phase: 'out' } : s)));

  const open = slots.filter((s) => (s.phase === 'in' || s.phase === 'steady') && s.p.status === 'pending').map((s) => s.p.id);
  if (slots.length === 0) return null;
  return (
    <div className="proposal-tray" aria-label="Proposals and changes from Claude">
      {open.length > 1 && (
        <div className="pending-bar">
          <span>{open.length} waiting for you</span>
          <span className="spacer" />
          <button className="btn small" disabled={busy} onClick={() => void review(open, [])}>Accept all</button>
          <button className="btn small ghost" disabled={busy} onClick={() => void review([], open)}>Reject all</button>
        </div>
      )}
      {slots.map((s) => (
        <TrayCard key={s.key} slot={s} busy={busy} review={review} revert={revert}
          onGone={() => remove(s.key)} onSettled={() => settle(s.key)} onReverted={() => close(s.key)} />
      ))}
    </div>
  );
}

function TrayCard({ slot, busy, review, revert, onGone, onSettled, onReverted }: {
  slot: Slot; busy: boolean; review: Review; revert: Revert; onGone: () => void; onSettled: () => void; onReverted: () => void;
}) {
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
      // Slides up from the bottom of the tray, pushing the cards above it up as it opens.
      const h = el.offsetHeight;
      const a = el.animate([{ height: '0px', overflow: 'hidden' }, { height: `${h}px`, overflow: 'hidden' }], { duration: ms ?? OPEN_MS, easing: 'cubic-bezier(0.2, 0.8, 0.2, 1)' });
      newEl.current?.animate([{ transform: 'translateY(100%)', opacity: 0 }, { transform: 'none', opacity: 1 }], { duration: ms ?? OPEN_MS, easing: 'cubic-bezier(0.2, 0.8, 0.2, 1)' });
      return () => a.cancel();
    }
    if (phase === 'out') {
      const a = el.animate([{ height: `${el.offsetHeight}px`, opacity: 1, overflow: 'hidden' }, { height: '0px', opacity: 0, overflow: 'hidden' }], { duration: ms ?? CLOSE_MS, easing: 'cubic-bezier(0.55, 0, 0.45, 1)', fill: 'forwards' });
      a.onfinish = onGone;
      return () => a.cancel();
    }
    if (phase === 'morph' || phase === 'reverted') {
      // Both are laid out now: the old one over the top (absolute), the new one in the flow.
      const from = oldEl.current?.offsetHeight ?? el.offsetHeight;
      const to = newEl.current?.offsetHeight ?? el.offsetHeight;
      const d = ms ?? MORPH_MS;
      const a = el.animate([{ height: `${from}px`, overflow: 'hidden' }, { height: `${to}px`, overflow: 'hidden' }], { duration: d, easing: 'cubic-bezier(0.4, 0, 0.2, 1)' });
      oldEl.current?.animate([{ opacity: 1 }, { opacity: 0 }], { duration: d * 0.5, easing: 'ease-in', fill: 'forwards' });
      newEl.current?.animate([{ opacity: 0 }, { opacity: 1 }], { duration: d * 0.55, delay: d * 0.45, easing: 'ease-out', fill: 'backwards' });
      if (phase === 'morph') {
        a.onfinish = onSettled;
        return () => a.cancel();
      }
      // Reverted: the strip holds for a moment, then closes up like any card.
      let timer = 0;
      a.onfinish = () => { timer = window.setTimeout(onReverted, ms === 0 ? 600 : REVERTED_HOLD_MS); };
      return () => { a.cancel(); window.clearTimeout(timer); };
    }
  }, [phase]); // eslint-disable-line react-hooks/exhaustive-deps

  const inert = phase !== 'in' && phase !== 'steady';
  const shown = phase === 'morph' ? slot.next! : slot.p;
  // A card closing after Revert stays the strip on its way out (it doesn't turn back into the card).
  const strip = phase === 'reverted' || (phase === 'out' && slot.next?.status === 'reverted');
  return (
    <div ref={box} className={`tray-card ${phase}`}>
      {phase === 'morph' && <div ref={oldEl} className="tray-card-old was-held" aria-hidden><ProposalCard p={slot.p} busy review={noop} inChat /><HeldNote /></div>}
      {phase === 'reverted' && <div ref={oldEl} className="tray-card-old" aria-hidden><ProposalCard p={slot.p} busy review={noop} inChat /></div>}
      <div ref={newEl} className="tray-card-body" aria-hidden={phase === 'out' || undefined}>
        {strip
          ? <RevertedNote summary={slot.p.summary} />
          : <ProposalCard p={shown} busy={busy || inert} review={review} revert={revert} inChat />}
        {phase === 'held' && <HeldNote />}
      </div>
    </div>
  );
}

const noop: Review = async () => {};

const HeldNote = () => <div className="tray-held-note">Rejected: you replied instead. Waiting for what Claude proposes next…</div>;

const RevertedNote = ({ summary }: { summary: string }) => (
  <div className="reverted-note" role="status">
    <span className="reverted-icon"><Undo2 aria-hidden /></span>
    <span className="reverted-text"><span className="reverted-what">Reverted</span>{summary}</span>
  </div>
);
