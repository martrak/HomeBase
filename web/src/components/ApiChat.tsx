import { Check, LoaderCircle, Paperclip, TriangleAlert } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import type { Proposal } from '../api';
import { apiChat, arrivedProposals, useChat, type ChatItem } from '../assistant/apiChat';
import { ProposalCard, useReview, type Review } from './ProposalCard';
import { readStored, writeStored } from '../storage';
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
  show_date: 'Moved the calendar',
  highlight: 'Highlighted on the calendar',
};

function toolLabel(name: string) {
  if (toolLabels[name]) return toolLabels[name];
  if (name.startsWith('propose_')) return `Proposed: ${name.slice(8).replace(/_/g, ' ')}`;
  return name.replace(/_/g, ' ');
}

const SHARE_KEY = 'hb.proposalShare';
const DEFAULT_SHARE = 0.4;

/** The assistant's conversation, with the proposals waiting for review in a resizable pane above it. */
export function ApiChat({ proposals }: { proposals: Proposal[] }) {
  const { items, busy } = useChat();
  const { busy: reviewing, review } = useReview();
  // Everything waiting for the user, oldest first: this conversation's and any left from earlier ones.
  const pending = proposals.filter((p) => p.status === 'pending').sort((a, b) => a.createdAt.localeCompare(b.createdAt));
  const wrap = useRef<HTMLDivElement>(null);
  /** The share of the height the proposals pane takes, set with the grip and remembered on this device. */
  const [share, setShare] = useState(() => {
    const v = Number(readStored(SHARE_KEY));
    return v > 0 && v < 1 ? v : DEFAULT_SHARE;
  });
  const box = useRef<HTMLDivElement>(null);
  /** Follow new text only while the reader is at the bottom, so scrolling up during a reply sticks. */
  const atBottom = useRef(true);
  const last = items[items.length - 1];

  useEffect(() => {
    const el = box.current;
    if (el && atBottom.current) el.scrollTop = el.scrollHeight;
  }, [items.length, last, busy, proposals]);

  return (
    <div className="api-chat-wrap" ref={wrap}>
      {pending.length > 0 && (
        <>
          <PinnedProposals pending={pending} busy={reviewing} review={review} share={share} />
          <PaneSplit container={wrap} share={share} onChange={setShare} onEnd={(s) => writeStored(SHARE_KEY, String(s))} opening={pending.some((p) => arrivedProposals.has(p.id))} />
        </>
      )}
      <div className="api-chat" ref={box} onScroll={(e) => {
        const el = e.currentTarget;
        atBottom.current = el.scrollHeight - el.scrollTop - el.clientHeight < 40;
      }}>
        {items.length === 0 && (
          <p className="empty-note">
            Ask about the week, free time or childcare, or attach a screenshot or flyer to import events.
            Anything Claude wants to change shows up above the chat first, for you to accept.
          </p>
        )}
        {items.map((it, i) => <Item key={i} item={it} last={i === items.length - 1} />)}
        {busy && last?.kind !== 'assistant' && <div className="chat-typing" aria-label="Claude is working">●●●</div>}
      </div>
    </div>
  );
}

function Item({ item, last }: { item: ChatItem; last: boolean }) {
  switch (item.kind) {
    case 'end':
      return (
        <div className="chat-end" role="separator" aria-label="End of conversation">
          <span className="chat-end-label">End of conversation</span>
          {last && (
            <button className="btn small chat-end-reopen" title="Keep this conversation going: your next message continues it" onClick={() => void apiChat.keepGoing()}>
              Reopen
            </button>
          )}
        </div>
      );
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
      if (item.name === 'end_conversation') return null; // shown as the divider
      return (
        <div className={`tool-chip ${item.done ? '' : 'running'} ${item.isError ? 'bad' : ''}`} title={item.input}>
          {item.done ? (item.isError ? <TriangleAlert aria-hidden /> : <Check aria-hidden />) : <LoaderCircle className="spin" aria-hidden />} {toolLabel(item.name)}
        </div>
      );
    case 'error':
      return <div className="msg error-msg">{item.text}</div>;
    case 'proposals':
      return null; // pinned above the messages
  }
}

/** The proposals waiting for review, above the messages. Once decided they go (the review shows a toast). */
function PinnedProposals({ pending, busy, review, share }: { pending: Proposal[]; busy: boolean; review: Review; share: number }) {
  const ids = pending.map((p) => p.id);
  const pane = useRef<HTMLDivElement>(null);
  // Opened by a proposal that just arrived (not one waiting when the page loaded): grow in rather than appear.
  const [opening] = useState(() => ids.some((id) => arrivedProposals.has(id)));
  const newest = [...ids].reverse().find((id) => arrivedProposals.has(id));

  // Bring a card that just arrived into view, once it has started easing in.
  useEffect(() => {
    if (!newest) return;
    const card = pane.current?.querySelector<HTMLElement>(`[data-proposal="${CSS.escape(newest)}"]`);
    const reduce = window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    const t = window.setTimeout(() => card?.scrollIntoView({ block: 'nearest', behavior: reduce ? 'auto' : 'smooth' }), 120);
    return () => window.clearTimeout(t);
  }, [newest]);

  return (
    <div ref={pane} className={`chat-pinned ${opening ? 'opening' : ''}`} style={{ height: `${share * 100}%` }}>
      <div className="chat-pinned-head">
        <span>{pending.length} waiting for you</span>
        <span className="spacer" />
        {pending.length > 1 && (
          <>
            <button className="btn small" disabled={busy} onClick={() => void review(ids, [])}>Accept all</button>
            <button className="btn small ghost" disabled={busy} onClick={() => void review([], ids)}>Reject all</button>
          </>
        )}
      </div>
      {pending.map((p) => (
        <div key={p.id} data-proposal={p.id} className={arrivedProposals.has(p.id) ? 'arriving' : undefined}>
          <ProposalCard p={p} busy={busy} review={review} inChat />
        </div>
      ))}
    </div>
  );
}

/**
 * The bar between the proposals and the chat, with a grip in the middle: drag it (or use the arrow keys) to give
 * either more room; double-click puts it back.
 */
function PaneSplit({ container, share, onChange, onEnd, opening }: {
  container: React.RefObject<HTMLDivElement | null>; share: number; onChange: (s: number) => void; onEnd: (s: number) => void; opening: boolean;
}) {
  // Fades in with the pane when it opens for a proposal that just arrived (decided on mount, like the pane).
  const [fade] = useState(opening);
  const clamp = (s: number) => Math.min(0.85, Math.max(0.12, s));
  const start = (e: React.PointerEvent) => {
    const box = container.current?.getBoundingClientRect();
    if (!box || box.height === 0) return;
    e.preventDefault();
    let s = share;
    const move = (ev: PointerEvent) => { s = clamp((ev.clientY - box.top) / box.height); onChange(s); };
    const up = () => {
      window.removeEventListener('pointermove', move);
      window.removeEventListener('pointerup', up);
      window.removeEventListener('pointercancel', up);
      document.body.classList.remove('resizing-rows');
      onEnd(s);
    };
    document.body.classList.add('resizing-rows');
    window.addEventListener('pointermove', move);
    window.addEventListener('pointerup', up);
    window.addEventListener('pointercancel', up);
  };
  const nudge = (d: number) => { const s = clamp(share + d); onChange(s); onEnd(s); };
  return (
    <div
      className={`pane-split ${fade ? 'opening' : ''}`} role="separator" aria-orientation="horizontal" aria-label="Resize proposals and chat"
      aria-valuenow={Math.round(share * 100)} aria-valuemin={12} aria-valuemax={85} tabIndex={0}
      title="Drag to resize · double-click to reset"
      onPointerDown={start}
      onDoubleClick={() => nudge(DEFAULT_SHARE - share)}
      onKeyDown={(e) => {
        if (e.key === 'ArrowUp') { e.preventDefault(); nudge(-0.05); }
        if (e.key === 'ArrowDown') { e.preventDefault(); nudge(0.05); }
      }}
    >
      <span className="pane-grip" aria-hidden />
    </div>
  );
}
