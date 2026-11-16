import { useEffect, useState } from 'react';
import { api, type Proposal } from '../api';
import { errorText, useApp } from '../state';
import { Terminal } from './Terminal';
import { ApiChat } from './ApiChat';
import { useApiKey } from '../assistant/apiKey';
import { apiChat, MODEL, useChat } from '../assistant/apiChat';
import { formatCost, useTotalCost } from '../assistant/apiCost';
import { Composer } from './Composer';
import { ReviewList } from './ReviewList';
import { ChangeLog } from './ChangeLog';
import './AssistantPane.css';

export function AssistantPane() {
  const app = useApp();
  const { boot, version } = app;
  const apiMode = useApiKey() !== null;
  const chat = useChat();
  const totalCost = useTotalCost();
  const [tab, setTab] = useState<'chat' | 'review' | 'history'>('chat');
  const [proposals, setProposals] = useState<Proposal[]>([]);

  useEffect(() => {
    api.proposals().then(setProposals).catch(() => {});
  }, [version, boot.pending]);

  const pending = proposals.filter((p) => p.status === 'pending');

  // Asking about an event happens in the chat tab.
  useEffect(() => { if (app.asking) setTab('chat'); }, [app.asking?.nonce]); // eslint-disable-line react-hooks/exhaustive-deps

  // Jump to the review list when Claude proposes something new (API mode shows proposals in the chat instead).
  const [seen, setSeen] = useState(0);
  useEffect(() => {
    if (pending.length > seen && !apiMode) setTab('review');
    setSeen(pending.length);
  }, [pending.length]); // eslint-disable-line react-hooks/exhaustive-deps

  const start = async () => {
    try { await api.startAssistant(); } catch (e) { app.toast(errorText(e), 'error'); }
  };

  return (
    <div className="assistant">
      <nav className="tabs">
        <button className={tab === 'chat' ? 'on' : ''} onClick={() => setTab('chat')}>Assistant</button>
        <button className={tab === 'review' ? 'on' : ''} onClick={() => setTab('review')}>
          Review {pending.length > 0 && <span className="badge">{pending.length}</span>}
        </button>
        <button className={tab === 'history' ? 'on' : ''} onClick={() => setTab('history')}>History</button>
        <span className="spacer" />
        {apiMode ? (
          <>
            <span className="status on" title={`Testing: talking to the Claude API (${MODEL}) with the key in Settings`}>● API</span>
            <span className="muted small" title={`Estimated cost of this conversation, from list prices. All conversations in this browser: ${formatCost(totalCost)}`}>{formatCost(chat.cost)}</span>
            {chat.busy && <button className="btn ghost small" title="Stop the reply" onClick={() => apiChat.stop()}>■</button>}
            <button className="btn ghost small" title="Start a new conversation" disabled={chat.items.length === 0} onClick={() => apiChat.reset()}>New chat</button>
          </>
        ) : (
          <span className={`status ${boot.assistant.active ? 'on' : 'off'}`} title={boot.assistant.active ? 'Claude is running' : 'Claude is not running'}>
            ● {boot.assistant.active ? 'Claude' : 'Stopped'}
          </span>
        )}
        {!apiMode && boot.assistant.active && <button className="btn ghost small" title="Restart the Claude session" onClick={() => api.restartAssistant().catch((e) => app.toast(errorText(e), 'error'))}>↻</button>}
      </nav>
      <div className="tab-body" hidden={tab !== 'chat'}>
        {!apiMode && !boot.assistant.active && (
          <div className="banner">
            <span>{boot.assistant.error ?? 'The assistant isn\'t running. The calendar still works.'}</span>
            <button className="btn primary small" onClick={() => void start()}>Start assistant</button>
          </div>
        )}
        {apiMode ? <ApiChat proposals={proposals} /> : <Terminal />}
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
