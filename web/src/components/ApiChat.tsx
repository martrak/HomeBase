import { Check, LoaderCircle, Paperclip, TriangleAlert } from 'lucide-react';
import { useCallback, useEffect, useLayoutEffect, useReducer, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import type { Proposal } from '../api';
import { apiChat, arrivedProposals, useChat, type ChatItem } from '../assistant/apiChat';
import { ProposalCard, useReview, type Review } from './ProposalCard';
import { Sheet } from './Sheet';
import './ApiChat.css';

/** Friendly names for the tool chips; anything missing shows the tool name. */
const toolLabels: Record<string, string> = {
  get_context: 'Read the household',
  list_events: 'Looked at events',
  get_event: 'Opened an event',
  search_events: 'Searched events',
  find_free_time: 'Looked for free time',
  find_conflicts: 'Checked for problems',
  find_care_gaps: 'Checked childcare',
  get_coverage: 'Checked who has the kids',
  check_draft: 'Checked the draft',
  upcoming: "Looked at what's next",
  important_dates: 'Looked at important dates',
  list_changes: 'Read the change log',
  list_holidays: 'Looked at holidays',
  list_proposals: 'Read proposals',
  list_places: 'Looked at places',
  get_travel_time: 'Checked travel time',
  withdraw_proposal: 'Withdrew a proposal',
  propose_events: 'Proposed events',
  propose_update: 'Proposed a change',
  propose_delete: 'Proposed a delete',
  show_date: 'Moved the calendar',
  highlight: 'Highlighted on the calendar',
  set_filter: 'Filtered the calendar',
};

function toolLabel(name: string) {
  if (toolLabels[name]) return toolLabels[name];
  if (name.startsWith('propose_')) return `Proposed: ${name.slice(8).replace(/_/g, ' ')}`;
  return name.replace(/_/g, ' ');
}

const decidedLabel: Record<string, string> = {
  accepted: 'Accepted', auto_accepted: 'Auto-accepted', rejected: 'Rejected', expired: 'Expired', failed: "Couldn't apply",
};

/** What a proposal item in the chat needs: the proposals by ID, how to review them, and where each pending card sticks. */
interface ProposalsCtx {
  byId: Map<string, Proposal>;
  busy: boolean;
  review: Review;
  /** Sticky offset of each pending card, so they stack at the top instead of covering each other. */
  tops: Map<string, number>;
  observe: (key: string) => (el: HTMLElement | null) => void;
}

/** How long a card arriving takes to open; its height grows with it, and the bottom pin follows it frame by frame. */
const OPEN_MS = 420;
/** Proposals whose opening has played in this page, so a re-render or remount doesn't play it again. */
const opened = new Set<string>();

/**
 * The assistant's conversation. Proposals sit in it where they were made: a pending one scrolls up with the
 * conversation until it reaches the top, then stays there (stacked under any others) until it's decided; a decided
 * one becomes a one-line note that scrolls past. Pending proposals from earlier conversations stick at the top too.
 */
export function ApiChat({ proposals }: { proposals: Proposal[] }) {
  const { items, busy } = useChat();
  const { busy: reviewing, review } = useReview();
  const { box, content } = useBottomPin();
  const last = items[items.length - 1];

  const byId = new Map(proposals.map((p) => [p.id, p]));
  const isPending = (id: string) => byId.get(id)?.status === 'pending';
  const inChat = [...new Set(items.flatMap((it) => (it.kind === 'proposals' ? it.items.map((m) => m.id) : [])))];
  const shown = new Set(inChat);
  const earlier = proposals.filter((p) => p.status === 'pending' && !shown.has(p.id)).sort((a, b) => a.createdAt.localeCompare(b.createdAt));
  // Sticky order is document order: the bar, then earlier conversations' proposals, then this one's.
  const stack = [...earlier.map((p) => p.id), ...inChat.filter(isPending)];
  const bar = stack.length > 1;

  const heights = useStickyHeights();
  const tops = new Map<string, number>();
  let top = bar ? heights.get('__bar') ?? 0 : 0;
  for (const id of stack) { tops.set(id, top); top += heights.get(id) ?? 0; } // each card's height includes its strip of background
  const ctx: ProposalsCtx = { byId, busy: reviewing, review, tops, observe: heights.observe };

  // Reopen goes on the latest divider; past it, it deletes what came after (once confirmed).
  const latestEnd = items.map((it) => it.kind).lastIndexOf('end');
  const laterCount = latestEnd < 0 ? 0 : items.slice(latestEnd + 1).filter((it) => it.kind === 'user' || it.kind === 'assistant').length;

  // Ending by hand: while it's open, has something in it and Claude isn't replying.
  const canEnd = !busy && items.length > 0 && last?.kind !== 'end';

  // What Claude did last in the reply under way (or just finished): one line under the chat instead of a chip per tool.
  const lastUser = items.map((it) => it.kind).lastIndexOf('user');
  const activity = items.slice(lastUser + 1).filter((it): it is Extract<ChatItem, { kind: 'tool' }> => it.kind === 'tool' && it.name !== 'end_conversation').at(-1);

  return (
    <div className="api-chat-wrap">
      <div className="api-chat" ref={box}>
        <div className="api-chat-content" ref={content}>
          {bar && (
            <div className="pending-bar" ref={heights.observe('__bar')}>
              <span>{stack.length} waiting for you</span>
              <span className="spacer" />
              <button className="btn small" disabled={reviewing} onClick={() => void review(stack, [])}>Accept all</button>
              <button className="btn small ghost" disabled={reviewing} onClick={() => void review([], stack)}>Reject all</button>
            </div>
          )}
          {earlier.map((p) => <PendingCard key={p.id} p={p} ctx={ctx} />)}
          {items.length === 0 && earlier.length === 0 && (
            <p className="empty-note">
              Ask about the week, free time or childcare, or attach a screenshot or flyer to import events.
              Anything Claude wants to change shows up here as a proposal; nothing changes until you accept.
            </p>
          )}
          {items.map((it, i) => <Item key={i} item={it} last={i === items.length - 1} latestEnd={i === latestEnd} later={i === latestEnd ? laterCount : 0} ctx={ctx} />)}
          {busy && last?.kind !== 'assistant' && <div className="chat-typing" aria-label="Claude is working">●●●</div>}
        </div>
      </div>
      {(activity || canEnd) && (
        <div className="chat-foot">
          {activity ? (
            <div className={`chat-activity ${activity.done ? '' : 'running'} ${activity.isError ? 'bad' : ''}`} title={activity.input} aria-live="polite">
              {activity.done ? (activity.isError ? <TriangleAlert aria-hidden /> : <Check aria-hidden />) : <LoaderCircle className="spin" aria-hidden />} {toolLabel(activity.name)}
            </div>
          ) : <span className="spacer" />}
          {canEnd && (
            <button className="btn ghost small chat-end-btn" title="End this conversation: your next message starts a new chat" onClick={() => void apiChat.end()}>
              End conversation
            </button>
          )}
        </div>
      )}
    </div>
  );
}

/**
 * The end-of-conversation divider. The latest one has Reopen: right away while nothing came after it, otherwise
 * after confirming, since the messages after it are deleted.
 */
function EndDivider({ reopen, last, later }: { reopen: boolean; last: boolean; later: number }) {
  const { busy } = useChat();
  const [confirming, setConfirming] = useState(false);
  const discards = !last;
  return (
    <div className="chat-end" role="separator" aria-label="End of conversation">
      <span className="chat-end-label">End of conversation</span>
      {reopen && (
        <button className="btn small chat-end-reopen" disabled={busy}
          title={discards ? 'Go back to the conversation before this divider' : 'Keep this conversation going: your next message continues it'}
          onClick={() => (discards ? setConfirming(true) : void apiChat.keepGoing())}>
          Reopen
        </button>
      )}
      {confirming && createPortal(
        <Sheet variant="dialog" title="Reopen the earlier conversation?" onClose={() => setConfirming(false)}
          footer={<>
            <span className="spacer" />
            <button type="button" className="btn ghost" onClick={() => setConfirming(false)}>Cancel</button>
            <button type="button" className="btn danger" onClick={() => { setConfirming(false); void apiChat.keepGoing(true); }}>Delete and reopen</button>
          </>}>
          <p>
            This deletes the conversation after the divider
            {later > 0 ? ` (${later} message${later === 1 ? '' : 's'})` : ''} and can't be undone. Your next message carries on
            the earlier conversation.
          </p>
          <p className="muted small">Proposals made there stay: anything still waiting for you shows at the top of the chat.</p>
        </Sheet>,
        document.body,
      )}
    </div>
  );
}

/** How close to the bottom (px) counts as being at it, so the chat follows what comes in. */
const PIN_SLACK = 40;

/**
 * Keeps the chat at the bottom while the reader is there, as the only thing that scrolls it. A ResizeObserver on the
 * conversation (and on the scroller, for pane resizes) runs after layout and before paint, so streaming text, a card
 * growing open and one closing are each followed in the frame they change: the conversation glides with the card
 * rather than a frame behind it, and no second writer fights it.
 *
 * The reader's scrolls are told from the pin's by the offset it last wrote. Scrolling up unpins (even a little, so
 * the next line of text doesn't yank them back); getting back within PIN_SLACK of the bottom pins again. Nothing is
 * written while a finger is down, so a drag isn't fought. Scroll anchoring is off while pinned (the pin is in charge)
 * and on otherwise, so what the reader is looking at stays put as content above it changes.
 */
function useBottomPin() {
  const box = useRef<HTMLDivElement>(null);
  const content = useRef<HTMLDivElement>(null);
  useLayoutEffect(() => {
    const el = box.current, inner = content.current;
    if (!el || !inner) return;
    let pinned = true;
    let held = false;
    let written = -1; // the offset the pin last set
    let last = el.scrollTop; // the offset at the last scroll event, for its direction
    const gap = () => el.scrollHeight - el.scrollTop - el.clientHeight;
    const setPinned = (v: boolean) => {
      pinned = v;
      el.style.overflowAnchor = v ? 'none' : '';
    };
    const pin = () => {
      if (!pinned || held) return;
      const target = el.scrollHeight - el.clientHeight;
      if (Math.abs(el.scrollTop - target) >= 1) el.scrollTop = target;
      written = last = el.scrollTop; // read back: the browser clamps and rounds it
    };
    const onScroll = () => {
      const now = el.scrollTop;
      const up = now < last - 0.5;
      last = now;
      if (Math.abs(now - written) < 1) return; // the pin's own write
      const g = gap();
      // At the very bottom it's pinned however it got there (content shrinking clamps the offset upward too).
      if (g < 1) setPinned(true);
      else if (up) setPinned(false);
      else if (g < PIN_SLACK) setPinned(true);
    };
    const onTouchStart = () => { held = true; };
    const onTouchEnd = () => { held = false; if (gap() < PIN_SLACK) setPinned(true); pin(); };
    setPinned(true);
    const ro = new ResizeObserver(pin);
    ro.observe(inner);
    ro.observe(el);
    const opts = { passive: true };
    el.addEventListener('scroll', onScroll, opts);
    el.addEventListener('touchstart', onTouchStart, opts);
    el.addEventListener('touchend', onTouchEnd, opts);
    el.addEventListener('touchcancel', onTouchEnd, opts);
    return () => {
      ro.disconnect();
      el.removeEventListener('scroll', onScroll);
      el.removeEventListener('touchstart', onTouchStart);
      el.removeEventListener('touchend', onTouchEnd);
      el.removeEventListener('touchcancel', onTouchEnd);
    };
  }, []);
  return { box, content };
}

/**
 * Heights of the sticky elements (keyed), kept current with a ResizeObserver, for stacking their offsets. A card
 * counts at its full height while it grows open (its scrollHeight: the animation only clips it), so the opening
 * doesn't re-render the whole chat every frame; state changes only when a height really does.
 */
function useStickyHeights() {
  const [heights, setHeights] = useState<Map<string, number>>(() => new Map());
  const current = useRef(heights);
  const observer = useRef<ResizeObserver | null>(null);
  const keys = useRef(new WeakMap<Element, string>());
  const refs = useRef(new Map<string, (el: HTMLElement | null) => void>());

  const getObserver = () => {
    observer.current ??= new ResizeObserver((entries) => {
      let next: Map<string, number> | null = null;
      for (const e of entries) {
        const key = keys.current.get(e.target);
        if (!key) continue;
        const t = e.target as HTMLElement;
        const h = Math.round(Math.max(t.offsetHeight, t.scrollHeight));
        if (current.current.get(key) !== h) (next ??= new Map(current.current)).set(key, h);
      }
      if (next) { current.current = next; setHeights(next); }
    });
    return observer.current;
  };
  useEffect(() => () => observer.current?.disconnect(), []);

  /** A stable callback ref per key, so React doesn't detach and re-attach it on every render. */
  const observe = useCallback((key: string) => {
    let ref = refs.current.get(key);
    if (!ref) {
      let current: HTMLElement | null = null;
      ref = (el) => {
        if (current) getObserver().unobserve(current);
        current = el;
        if (el) { keys.current.set(el, key); getObserver().observe(el); }
      };
      refs.current.set(key, ref);
    }
    return ref;
  }, []);

  return { get: (key: string) => heights.get(key), observe };
}

/** A pending proposal: sticks at the top once it gets there, at its place in the stack. */
function PendingCard({ p, ctx }: { p: Proposal; ctx: ProposalsCtx }) {
  const el = useRef<HTMLDivElement | null>(null);
  const observe = ctx.observe(p.id);
  const ref = useCallback((node: HTMLDivElement | null) => { el.current = node; observe(node); }, [observe]);
  // Just arrived: grow its height from nothing while it opens (CSS: middle out); the bottom pin follows the growth.
  const [opening] = useState(() => arrivedProposals.has(p.id) && !opened.has(p.id));
  useLayoutEffect(() => {
    const node = el.current;
    if (!opening || !node) return;
    opened.add(p.id);
    if (window.matchMedia('(prefers-reduced-motion: reduce)').matches) return;
    const anim = node.animate([{ height: '0px', overflow: 'hidden' }, { height: `${node.offsetHeight}px`, overflow: 'hidden' }],
      { duration: OPEN_MS, easing: 'cubic-bezier(0.2, 0.8, 0.2, 1)' });
    return () => anim.cancel();
  }, []); // eslint-disable-line react-hooks/exhaustive-deps
  return (
    <div
      ref={ref}
      className={`chat-proposal pending ${opening ? 'arriving' : ''}`}
      style={{ top: ctx.tops.get(p.id) ?? 0 }}
    >
      <ProposalCard p={p} busy={ctx.busy} review={ctx.review} inChat />
    </div>
  );
}

/**
 * A card that was just decided closes like a shutter, its bottom edge rising, down to the height of its outcome
 * line: the card's contents fade out as the line fades in at the top. Withdrawn ones have no line and shut fully.
 */
function ClosingCard({ card, p, top, onDone }: { card: Proposal; p: Proposal; top: number | undefined; onDone: () => void }) {
  const el = useRef<HTMLDivElement>(null);
  const body = useRef<HTMLDivElement>(null);
  const lineEl = useRef<HTMLDivElement>(null);
  const hasLine = p.status !== 'withdrawn';
  useLayoutEffect(() => {
    const node = el.current;
    if (!node) { onDone(); return; }
    // Stuck at the top, its outcome line belongs further up, out of view: shut all the way. Otherwise close down to
    // exactly the line, which is already in place when the real one takes over, so nothing pops.
    let stuck = false;
    if (top !== undefined) {
      const at = node.getBoundingClientRect().top;
      node.style.position = 'static';
      stuck = node.getBoundingClientRect().top < at - 1;
      node.style.position = '';
    }
    const to = hasLine && !stuck ? lineEl.current?.offsetHeight ?? 0 : 0;
    const reduce = window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    const ms = reduce ? 0 : 420;
    const anim = node.animate([{ height: `${node.offsetHeight}px` }, { height: `${to}px` }], { duration: ms, easing: 'cubic-bezier(0.55, 0, 0.45, 1)', fill: 'forwards' });
    body.current?.animate([{ opacity: 1 }, { opacity: 0 }], { duration: ms * 0.5, easing: 'ease-in', fill: 'forwards' });
    if (to > 0) lineEl.current?.animate([{ opacity: 0 }, { opacity: 1 }], { duration: ms * 0.5, delay: ms * 0.45, easing: 'ease-out', fill: 'both' });
    anim.onfinish = onDone;
    return () => anim.cancel();
  }, []); // eslint-disable-line react-hooks/exhaustive-deps
  return (
    <div ref={el} className={`chat-proposal closing ${top !== undefined ? 'pending' : ''}`} style={top !== undefined ? { top } : undefined}>
      <div ref={body} aria-hidden><ProposalCard p={card} busy review={async () => {}} inChat /></div>
      {hasLine && <div ref={lineEl} className="closing-line"><DecidedLine p={p} /></div>}
    </div>
  );
}

/** A decided proposal's one line: the outcome and what it was. */
function DecidedLine({ p }: { p: Proposal }) {
  return (
    <div className={`chat-decided ${p.status}`}>
      <span className="chat-decided-status">{decidedLabel[p.status] ?? p.status}</span> {p.summary}
      {p.reason && <span className="muted"> · {p.reason}</span>}
    </div>
  );
}

/** A proposal the chat made, at its place in the conversation: the card while pending, then a one-line outcome. */
function ChatProposal({ id, summary, ctx }: { id: string; summary: string; ctx: ProposalsCtx }) {
  const p = ctx.byId.get(id);
  // Seen pending in this page: when it's decided, the card closes (a shutter) before the outcome shows.
  const shown = useRef<{ card: Proposal; top: number | undefined } | null>(null);
  const [, rerender] = useReducer((n: number) => n + 1, 0);
  if (p?.status === 'pending') shown.current = { card: p, top: ctx.tops.get(id) };
  else if (shown.current && p) {
    const { card, top } = shown.current;
    return <ClosingCard card={card} p={p} top={top} onDone={() => { shown.current = null; rerender(); }} />;
  }
  // Not loaded yet, or long gone. One that just arrived is about to open as a card: a summary line now would only
  // vanish under it a moment later, jolting the conversation down and back up.
  if (!p) return arrivedProposals.has(id) && !opened.has(id) ? null : <div className="chat-decided">{summary}</div>;
  if (p.status === 'pending') return <PendingCard p={p} ctx={ctx} />;
  if (p.status === 'withdrawn') return null; // Claude replaced it with a newer proposal
  return <DecidedLine p={p} />;
}

function Item({ item, last, latestEnd, later, ctx }: { item: ChatItem; last: boolean; latestEnd: boolean; later: number; ctx: ProposalsCtx }) {
  switch (item.kind) {
    case 'end':
      return <EndDivider reopen={latestEnd} last={last} later={later} />;
    case 'user':
      return (
        <div className="msg user">
          {item.text && <div className="msg-text">{item.text}</div>}
          {item.files.length > 0 && <div className="msg-files"><Paperclip aria-hidden /> {item.files.join(', ')}</div>}
        </div>
      );
    case 'notice':
      return <div className="msg notice">{item.text}</div>;
    case 'assistant':
      return <div className="msg from-claude"><div className="msg-text">{item.text}</div></div>;
    case 'tool':
      return null; // the latest one shows in the activity line at the top; end_conversation is the divider
    case 'error':
      return <div className="msg error-msg">{item.text}</div>;
    case 'proposals':
      // Each card is a direct child of the conversation box, so it can stick at the top of the whole conversation.
      return <>{item.items.map((m) => <ChatProposal key={m.id} id={m.id} summary={m.summary} ctx={ctx} />)}</>;
  }
}
