import { useEffect, useRef } from 'react';
import { useChat, type ChatItem } from '../assistant/apiChat';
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

/** The API assistant's conversation (testing mode). */
export function ApiChat() {
  const { items, busy } = useChat();
  const box = useRef<HTMLDivElement>(null);
  /** Follow new text only while the reader is at the bottom, so scrolling up during a reply sticks. */
  const atBottom = useRef(true);
  const last = items[items.length - 1];

  useEffect(() => {
    const el = box.current;
    if (el && atBottom.current) el.scrollTop = el.scrollHeight;
  }, [items.length, last, busy]);

  return (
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
      {items.map((it, i) => <Item key={i} item={it} />)}
      {busy && last?.kind !== 'assistant' && <div className="chat-typing" aria-label="Claude is working">●●●</div>}
    </div>
  );
}

function Item({ item }: { item: ChatItem }) {
  switch (item.kind) {
    case 'user':
      return (
        <div className="msg user">
          {item.text && <div className="msg-text">{item.text}</div>}
          {item.files.length > 0 && <div className="msg-files">📎 {item.files.join(', ')}</div>}
        </div>
      );
    case 'notice':
      return <div className="msg notice">{item.text}</div>;
    case 'assistant':
      return <div className="msg from-claude"><div className="msg-text">{item.text}</div></div>;
    case 'tool':
      return (
        <div className={`tool-chip ${item.done ? '' : 'running'} ${item.isError ? 'bad' : ''}`} title={item.input}>
          {item.done ? (item.isError ? '⚠' : '✓') : '…'} {toolLabel(item.name)}
        </div>
      );
    case 'error':
      return <div className="msg error-msg">{item.text}</div>;
  }
}
