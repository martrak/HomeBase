import { Check, LoaderCircle, Paperclip, TriangleAlert } from 'lucide-react';
import { useLayoutEffect, useMemo, useRef, useState } from 'react';
import { useKeyboardOpen } from '../hooks/useKeyboardOpen';
import { createPortal } from 'react-dom';
import type { Proposal } from '../api';
import { apiChat, appliedInChat, useChat, type ChatItem } from '../assistant/apiChat';
import { AcceptedNote, type Revert } from './ProposalCard';
import { ProposalTray, useRevert } from './ProposalTray';
import { SlideAway } from './SlideAway';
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

/**
 * The assistant's conversation. Proposals waiting for review (and changes applied in auto mode) slide up into it as its
 * latest entries, below the last message (ProposalTray).
 */
export function ApiChat({ proposals, patch }: { proposals: Proposal[]; patch: (p: Proposal) => void }) {
  const { items, busy, auto } = useChat();
  const applied = useMemo(() => appliedInChat(items), [items]);
  const byId = useMemo(() => new Map(proposals.map((p) => [p.id, p])), [proposals]);
  const { reverting, revert } = useRevert(patch);
  const { box, content } = useBottomPin();
  const keyboard = useKeyboardOpen();
  const last = items[items.length - 1];

  // Reopen goes on the latest divider; past it, it deletes what came after (once confirmed).
  const latestEnd = items.map((it) => it.kind).lastIndexOf('end');
  const laterCount = latestEnd < 0 ? 0 : items.slice(latestEnd + 1).filter((it) => it.kind === 'user' || it.kind === 'assistant').length;

  // Ending by hand: while it's open, has something in it and Claude isn't replying.
  const canEnd = !busy && items.length > 0 && last?.kind !== 'end';

  // What Claude did last in the reply under way (or just finished): one line under the chat instead of a chip per tool.
  const lastUser = items.map((it) => it.kind).lastIndexOf('user');
  const hidden = proposalTurnText(items);
  // Only the "Added" notes since the last message keep their prompts.
  const lastSent = items.map((it) => it.kind).findLastIndex((k) => k === 'user' || k === 'notice' || k === 'end');
  const shownLast = items.filter((_, i) => !hidden.has(i)).at(-1);

  const activity = items.slice(lastUser + 1).filter((it): it is Extract<ChatItem, { kind: 'tool' }> => it.kind === 'tool' && it.name !== 'end_conversation').at(-1);

  return (
    <div className="api-chat-wrap">
      <div className="api-chat" ref={box}>
        <div className="api-chat-content" ref={content}>
          {items.length === 0 && (
            <p className="empty-note">
              Ask about the week, free time or childcare, or attach a screenshot or flyer to import events.
              {auto
                ? <>Auto mode is on: Claude makes changes straight away and shows each one below with Revert. Childcare and ride fixes
                  Claude works out itself still wait for you to accept.</>
                : <>Anything Claude wants to change shows up below as a proposal; nothing changes until you accept.
                  Replying instead of accepting rejects it, and Claude proposes again.</>}
            </p>
          )}
          {items.map((it, i) => !hidden.has(i) && (
            <Item key={i} item={it} last={i === items.length - 1} latestEnd={i === latestEnd} later={i === latestEnd ? laterCount : 0} fresh={i > lastSent}
              live={it.kind === 'accepted' && it.id ? byId.get(it.id) : undefined} revert={revert} reverting={reverting} />
          ))}
          {busy && shownLast?.kind !== 'assistant' && <div className="chat-typing" aria-label="Claude is working">●●●</div>}
          <ProposalTray proposals={proposals} applied={applied} patch={patch} />
          {canEnd && (
            <button className="btn ghost small chat-end-btn" title="End this conversation: your next message starts a new chat" onClick={() => void apiChat.end()}>
              End conversation
            </button>
          )}
        </div>
      </div>
      {/* With the keyboard open there's little room: the conversation matters more than the last tool. */}
      {activity && (
        <SlideAway hidden={keyboard}><div className="chat-foot">
          <div className={`chat-activity ${activity.done ? '' : 'running'} ${activity.isError ? 'bad' : ''}`} title={activity.input} aria-live="polite">
            {activity.done ? (activity.isError ? <TriangleAlert aria-hidden /> : <Check aria-hidden />) : <LoaderCircle className="spin" aria-hidden />} {toolLabel(activity.name)}
          </div>
        </div></SlideAway>
      )}
    </div>
  );
}

/**
 * Claude's text in replies that made a proposal: not shown, since the card says it all (its pointers carry what
 * Claude would have asked). A reply runs from a message (the user's or the app's) to the next one.
 */
function proposalTurnText(items: ChatItem[]): Set<number> {
  const hidden = new Set<number>();
  let text: number[] = [];
  let proposed = false;
  const close = () => { if (proposed) text.forEach((i) => hidden.add(i)); text = []; proposed = false; };
  items.forEach((it, i) => {
    if (it.kind === 'user' || it.kind === 'notice' || it.kind === 'end') close();
    else if (it.kind === 'assistant') text.push(i);
    else if (it.kind === 'proposals') proposed = true;
  });
  close();
  return hidden;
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

function Item({ item, last, latestEnd, later, fresh, live, revert, reverting }: {
  item: ChatItem; last: boolean; latestEnd: boolean; later: number; fresh: boolean; live?: Proposal; revert: Revert; reverting: boolean;
}) {
  switch (item.kind) {
    case 'accepted':
      return <AcceptedNote summary={item.summary} type={item.type} proposal={item.proposal} prompts={fresh} live={live} outcome={item.outcome} revert={revert} busy={reverting} />;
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
      return null; // the cards are in the tray above the conversation
  }
}
