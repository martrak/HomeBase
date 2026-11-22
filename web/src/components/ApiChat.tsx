import { Check, LoaderCircle, Paperclip, TriangleAlert, X } from 'lucide-react';
import { useEffect, useRef } from 'react';
import type { Proposal } from '../api';
import { apiChat, useChat, type ChatItem } from '../assistant/apiChat';
import { ProposalCard, statusLabel, useReview, type Review } from './ProposalCard';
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

/** The assistant's conversation. */
export function ApiChat({ proposals }: { proposals: Proposal[] }) {
  const { items, busy } = useChat();
  const { busy: reviewing, review } = useReview();
  const byId = new Map(proposals.map((p) => [p.id, p]));
  // Every proposal made since the conversation last ended, oldest first; they're pinned above the messages.
  const lastEnd = items.map((it) => it.kind).lastIndexOf('end');
  const made = [...new Map(items.slice(lastEnd + 1).flatMap((it) => (it.kind === 'proposals' ? it.items : [])).map((m) => [m.id, m])).values()];
  const box = useRef<HTMLDivElement>(null);
  /** Follow new text only while the reader is at the bottom, so scrolling up during a reply sticks. */
  const atBottom = useRef(true);
  const last = items[items.length - 1];

  useEffect(() => {
    const el = box.current;
    if (el && atBottom.current) el.scrollTop = el.scrollHeight;
  }, [items.length, last, busy, proposals]);

  return (
    <div className="api-chat-wrap">
      {made.length > 0 && <PinnedProposals made={made} byId={byId} busy={reviewing} review={review} />}
      <div className="api-chat" ref={box} onScroll={(e) => {
        const el = e.currentTarget;
        atBottom.current = el.scrollHeight - el.scrollTop - el.clientHeight < 40;
      }}>
        {items.length === 0 && (
          <p className="empty-note">
            Ask about the week, free time or childcare, or attach a screenshot or flyer to import events.
            Anything Claude wants to change goes to Review first.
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
          <span className="chat-end-label">{last ? 'End of conversation · your next message starts a new chat' : 'New chat'}</span>
          {last && (
            <button className="chat-end-x" title="Keep this conversation going" aria-label="Keep this conversation going" onClick={() => void apiChat.keepGoing()}>
              <X aria-hidden />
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

/** This conversation's proposals, above the messages: full cards while pending, then a one-line outcome. */
function PinnedProposals({ made, byId, busy, review }: {
  made: { id: string; summary: string }[]; byId: Map<string, Proposal>; busy: boolean; review: Review;
}) {
  const pending = made.filter((m) => byId.get(m.id)?.status === 'pending').map((m) => m.id);
  return (
    <div className="chat-pinned">
      <div className="chat-pinned-head">
        <span>{pending.length ? `${pending.length} waiting for you` : 'Proposals in this chat'}</span>
        <span className="spacer" />
        {pending.length > 1 && <button className="btn small" disabled={busy} onClick={() => void review(pending, [])}>Accept all</button>}
      </div>
      {made.map(({ id, summary }) => {
        const p = byId.get(id);
        if (!p) return <div key={id} className="chat-decided">{summary}</div>;
        if (p.status === 'pending') return <ProposalCard key={id} p={p} busy={busy} review={review} inChat />;
        return (
          <div key={id} className={`chat-decided ${p.status}`}>
            <span className="pstatus">{statusLabel[p.status] ?? p.status}</span> {p.summary}
            {p.reason && <span className="muted"> · {p.reason}</span>}
          </div>
        );
      })}
    </div>
  );
}
