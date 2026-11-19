import { Square } from 'lucide-react';
import { useEffect, useState } from 'react';
import { api, type Proposal } from '../api';
import { useApp } from '../state';
import { ApiChat } from './ApiChat';
import { apiChat, formatCost, useChat } from '../assistant/apiChat';
import { Composer } from './Composer';
import { ReviewList } from './ReviewList';
import { ChangeLog } from './ChangeLog';
import './AssistantPane.css';

export function AssistantPane() {
  const app = useApp();
  const { boot, version } = app;
  const chat = useChat();
  const [tab, setTab] = useState<'chat' | 'review' | 'history'>('chat');
  const [proposals, setProposals] = useState<Proposal[]>([]);

  useEffect(() => {
    api.proposals().then(setProposals).catch(() => {});
  }, [version, boot.pending]);

  const pending = proposals.filter((p) => p.status === 'pending');

  // The conversation lives on the server; follow this user's turns.
  useEffect(() => { if (boot.userId) apiChat.connect(boot.userId); }, [boot.userId]);

  // Asking about an event happens in the chat tab.
  useEffect(() => { if (app.asking) setTab('chat'); }, [app.asking?.nonce]); // eslint-disable-line react-hooks/exhaustive-deps

  return (
    <div className="assistant">
      <nav className="tabs">
        <button className={tab === 'chat' ? 'on' : ''} onClick={() => setTab('chat')}>Assistant</button>
        <button className={tab === 'review' ? 'on' : ''} onClick={() => setTab('review')}>
          Review {pending.length > 0 && <span className="badge">{pending.length}</span>}
        </button>
        <button className={tab === 'history' ? 'on' : ''} onClick={() => setTab('history')}>History</button>
        <span className="spacer" />
        {chat.configured && (
          <>
            <span className="muted small" title="Estimated cost of this conversation, from list prices">{formatCost(chat.cost)}</span>
            {chat.busy && <button className="btn ghost small" title="Stop the reply" aria-label="Stop the reply" onClick={() => apiChat.stop()}><Square className="fill" aria-hidden /></button>}
            <button className="btn ghost small" title="Start a new conversation" disabled={chat.items.length === 0} onClick={() => void apiChat.reset()}>New chat</button>
          </>
        )}
      </nav>
      <div className="tab-body" hidden={tab !== 'chat'}>
        {!chat.configured && (
          <div className="banner">
            <span>The assistant isn't set up on the server (set ANTHROPIC_API_KEY and restart). The calendar works without it.</span>
          </div>
        )}
        <ApiChat proposals={proposals} />
        <Composer />
      </div>
      <div className="tab-body scroll" hidden={tab !== 'review'}>
        <ReviewList proposals={proposals} />
      </div>
      <div className="tab-body scroll" hidden={tab !== 'history'}>
        {tab === 'history' && <ChangeLog />}
      </div>
    </div>
  );
}
