import { useEffect, useLayoutEffect, useRef, useState } from 'react';
import { api, type Proposal } from '../api';
import { apiChat, arrivedProposals, unsavedNoteIds, useChat, type ChatItem, type Reply } from '../assistant/apiChat';
import { errorText, useApp } from '../state';
import { AcceptedNote, ProposalCard, useReview, type Review, type Revert } from './ProposalCard';
import './ProposalTray.css';

/**
 * Proposal cards, at the bottom of the conversation (its latest entries, under the last message), newest at the
 * bottom. A proposal arriving live slides up into the chat. A card never just disappears:
 *
 * - Accepted, rejected, reverted (auto mode) or withdrawn, it crossfades into its note ("Added: …", or struck through
 *   "Rejected: …") as the card resizes to it, and the note stays.
 * - Writing to Claude instead of accepting rejects the proposals this chat had waiting: their cards hold, dimmed, until
 *   the reply shows what replaces them. A follow-up proposal takes a held card's place (the old one fades out as the
 *   card resizes to the new one fading in); a held card nothing replaces crossfades into its "Rejected" note.
 * - A card applied in auto mode stays, marked done, with Revert, until the user writes again.
 *
 * The user's next message moves the notes (and the applied cards, as "Added" notes) into the conversation ahead of it,
 * in the same place, and saves them with it (apiChat).
 */

type Phase = 'in' | 'steady' | 'held' | 'morph' | 'decide' | 'settled' | 'out';
/** `next`: the card a held one is turning into (morph), or the decided proposal's latest state (decide, settled). */
interface Slot { key: string; p: Proposal; next?: Proposal; phase: Phase }

const OPEN_MS = 380;
const CLOSE_MS = 320;
const MORPH_MS = 460;
/** Proposals whose slide-in has played in this page, so a remount doesn't play it again. */
const opened = new Set<string>();
const reduced = () => window.matchMedia('(prefers-reduced-motion: reduce)').matches;

/**
 * The proposals this chat made since the user's last message, and those whose notes are waiting for it: the decided
 * ones among them show as notes here (after a reload, too) until that message moves them into the conversation.
 */
function recentProposals(items: ChatItem[]): Set<string> {
  const ids = new Set<string>(unsavedNoteIds());
  let since: string[] = [];
  for (const it of items) {
    if (it.kind === 'user' || it.kind === 'end') since = [];
    else if (it.kind === 'proposals') since.push(...it.items.map((m) => m.id));
  }
  since.forEach((id) => ids.add(id));
  return ids;
}

/** Proposals the conversation already has a note for: their cards (or notes) leave the tray, since the chat shows them. */
function notedProposals(items: ChatItem[]): Set<string> {
  return new Set(items.flatMap((it) => (it.kind === 'accepted' && it.id ? [it.id] : [])));
}

/**
 * Works out the cards to show from the last ones shown, the proposal list, the reply under way, the applied cards the
 * chat still shows (`applied`) and the conversation (`items`).
 */
function reconcile(prev: Slot[], proposals: Proposal[], reply: Reply | null, applied: Set<string>, items: ChatItem[]): Slot[] {
  const byId = new Map(proposals.map((p) => [p.id, p]));
  const noted = notedProposals(items);
  const showing = (p: Proposal) => p.status === 'pending' || (p.status === 'applied' && applied.has(p.id));
  const replied = new Set(reply?.held ?? []);
  // Held until the reply is done and every proposal it made has shown up in the list (or the pairing below is missed).
  const holding = !!reply && !(reply.done && reply.arrived.every((id) => byId.has(id)));
  // A note the conversation now has replaces its card here, in the same update, so nothing moves.
  const slots = prev.filter((s) => s.phase === 'morph' || !noted.has(s.p.id)).map((s) => ({ ...s }));
  const live = (s: Slot) => s.phase === 'in' || s.phase === 'steady' || s.phase === 'held';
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
    const latest = byId.get(s.p.id);
    if (s.phase === 'decide' || s.phase === 'settled') { if (latest) s.next = latest; continue; }
    if (!live(s)) continue;
    if (holding && replied.has(s.p.id) && latest?.status !== 'accepted') s.phase = 'held';
    else if (latest && showing(latest)) { s.p = latest; if (s.phase === 'held') s.phase = 'steady'; }
    // Decided: the card turns into its note.
    else if (latest) { s.next = latest; s.phase = 'decide'; }
    else s.phase = 'out';
  }

  // New ones go at the bottom, oldest first so the newest ends up lowest, next to the message box. Recent ones already
  // decided (after a reload, say) come back as their notes.
  const recent = recentProposals(items);
  const added: Slot[] = [];
  for (const p of proposals) {
    if (claimed.has(p.id)) continue;
    if (showing(p)) added.push({ key: p.id, p, phase: arrivedProposals.has(p.id) && !opened.has(p.id) ? 'in' : 'steady' });
    else if (recent.has(p.id) && !noted.has(p.id) && p.status !== 'pending') added.push({ key: p.id, p, next: p, phase: 'settled' });
  }
  added.sort((a, b) => a.p.createdAt.localeCompare(b.p.createdAt));
  return [...slots, ...added];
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
  const { reply, items } = useChat();
  const { busy: reviewing, review } = useReview();
  const { reverting, revert } = useRevert(patch);
  const busy = reviewing || reverting;
  const [slots, setSlots] = useState<Slot[]>(() => reconcile([], proposals, null, applied, items));
  const [seen, setSeen] = useState({ proposals, reply, applied, items });

  // Re-work the cards whenever the list, the reply, the applied set or the conversation changes (state derived from
  // props, kept between renders).
  if (seen.proposals !== proposals || seen.reply !== reply || seen.applied !== applied || seen.items !== items) {
    setSeen({ proposals, reply, applied, items });
    setSlots((prev) => reconcile(prev, proposals, reply, applied, items));
  }

  // A card that turned into its note: the note goes into the conversation with the next message.
  useEffect(() => {
    for (const s of slots) if (s.phase === 'decide' || s.phase === 'settled') apiChat.decided(s.next ?? s.p);
  }, [slots]);

  const remove = (key: string) => setSlots((prev) => prev.filter((s) => s.key !== key));
  const settle = (key: string) => setSlots((prev) => prev.map((s) => (s.key === key && s.next ? { ...s, p: s.next, next: undefined, phase: 'steady' } : s)));
  const decided = (key: string) => setSlots((prev) => prev.map((s) => (s.key === key && s.phase === 'decide' ? { ...s, phase: 'settled' } : s)));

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
          onGone={() => remove(s.key)} onSettled={() => settle(s.key)} onDecided={() => decided(s.key)} />
      ))}
    </div>
  );
}

function TrayCard({ slot, busy, review, revert, onGone, onSettled, onDecided }: {
  slot: Slot; busy: boolean; review: Review; revert: Revert; onGone: () => void; onSettled: () => void; onDecided: () => void;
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
      // Slides up from the bottom of the chat, pushing what's above it up as it opens.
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
    if (phase === 'morph' || phase === 'decide') {
      // Both are laid out now: the old card over the top (absolute), the new card or note in the flow.
      const from = oldEl.current?.offsetHeight ?? el.offsetHeight;
      const to = newEl.current?.offsetHeight ?? el.offsetHeight;
      const d = ms ?? MORPH_MS;
      const a = el.animate([{ height: `${from}px`, overflow: 'hidden' }, { height: `${to}px`, overflow: 'hidden' }], { duration: d, easing: 'cubic-bezier(0.4, 0, 0.2, 1)' });
      oldEl.current?.animate([{ opacity: 1 }, { opacity: 0 }], { duration: d * 0.5, easing: 'ease-in', fill: 'forwards' });
      newEl.current?.animate([{ opacity: 0 }, { opacity: 1 }], { duration: d * 0.55, delay: d * 0.45, easing: 'ease-out', fill: 'backwards' });
      a.onfinish = phase === 'morph' ? onSettled : onDecided;
      return () => a.cancel();
    }
  }, [phase]); // eslint-disable-line react-hooks/exhaustive-deps

  const inert = phase !== 'in' && phase !== 'steady';
  const note = phase === 'decide' || phase === 'settled';
  const shown = phase === 'morph' ? slot.next! : slot.p;
  const latest = slot.next ?? slot.p;
  // Keyed, so the card or note in the flow stays the same element as the old one over it goes.
  return (
    <div ref={box} className={`tray-card ${phase}`}>
      {phase === 'morph' && <div key="old" ref={oldEl} className="tray-card-old was-held" aria-hidden><ProposalCard p={slot.p} busy review={noop} inChat /><HeldNote /></div>}
      {phase === 'decide' && <div key="old" ref={oldEl} className="tray-card-old" aria-hidden><ProposalCard p={slot.p} busy review={noop} inChat /></div>}
      <div key="body" ref={newEl} className="tray-card-body" aria-hidden={phase === 'out' || undefined}>
        {note
          ? <AcceptedNote summary={latest.summary} type={latest.type} proposal={latest} prompts live={latest} revert={revert} busy={busy} />
          : <ProposalCard p={shown} busy={busy || inert} review={review} revert={revert} inChat />}
        {phase === 'held' && <HeldNote />}
      </div>
    </div>
  );
}

const noop: Review = async () => {};

const HeldNote = () => <div className="tray-held-note">Rejected: you replied instead. Waiting for what Claude proposes next…</div>;
