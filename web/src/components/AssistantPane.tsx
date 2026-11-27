import { Square, Zap } from 'lucide-react';
import { useEffect, useState } from 'react';
import { api, type Proposal } from '../api';
import { useApp } from '../state';
import { ApiChat } from './ApiChat';
import { apiChat, formatCost, useChat } from '../assistant/apiChat';
import { Composer } from './Composer';
import { ChangeLog } from './ChangeLog';
import './AssistantPane.css';

export function AssistantPane() {
  const app = useApp();
  const { boot, version } = app;
  const chat = useChat();
  const [tab, setTab] = useState<'chat' | 'history'>('chat');
  const [proposals, setProposals] = useState<Proposal[]>([]);

  useEffect(() => {
    api.proposals().then(setProposals).catch(() => {});
  }, [version, boot.pending]);
  useEffect(() => apiChat.track(proposals), [proposals]);
  // A proposal the pane changed itself (a revert): shown at once, without waiting for the reload.
  const patch = (p: Proposal) => setProposals((list) => list.map((x) => (x.id === p.id ? p : x)));


  // The conversation lives on the server; follow this user's turns.
  useEffect(() => { if (boot.userId) apiChat.connect(boot.userId); }, [boot.userId]);

  // Asking about an event happens in the chat tab (so does reviewing proposals: the pane above the chat).
  useEffect(() => { if (app.asking) setTab('chat'); }, [app.asking?.nonce]); // eslint-disable-line react-hooks/exhaustive-deps

  return (
    <div className="assistant">
      <nav className="tabs">
        <button className={tab === 'chat' ? 'on' : ''} onClick={() => setTab('chat')}>
          Assistant {boot.pending > 0 && <span className="badge">{boot.pending}</span>}
        </button>
        <button className={tab === 'history' ? 'on' : ''} onClick={() => setTab('history')}>History</button>
        <span className="spacer" />
        {chat.configured && !app.readOnly && (
          <button className={`btn ghost small auto-toggle ${chat.auto ? 'on' : ''}`} aria-pressed={chat.auto}
            title={chat.auto
              ? 'Auto mode is on: Claude makes changes straight away, each with Revert. Care plans Claude works out still wait for you. Click to review everything first.'
              : 'Auto mode: let Claude make changes straight away instead of proposing them (each one has Revert; care plans Claude works out still wait for you)'}
            onClick={() => apiChat.setAuto(!chat.auto)}>
            <Zap className={chat.auto ? 'fill' : ''} aria-hidden /> Auto
          </button>
        )}
        {chat.configured && (
          <>
            {chat.showCost && <span className="muted small" title="Estimated cost of this conversation, from list prices">{formatCost(chat.cost)}</span>}
            {chat.busy && <button className="btn ghost small" title="Stop the reply" aria-label="Stop the reply" onClick={() => apiChat.stop()}><Square className="fill" aria-hidden /></button>}
          </>
        )}
      </nav>
      <div className="tab-body" hidden={tab !== 'chat'}>
        {!chat.configured && (
          <div className="banner">
            <span>The assistant isn't set up on the server (set ANTHROPIC_API_KEY and restart). The calendar works without it.</span>
          </div>
        )}
        <ApiChat proposals={proposals} patch={patch} />
        <Composer />
      </div>
      <div className="tab-body scroll" hidden={tab !== 'history'}>
        {tab === 'history' && <ChangeLog />}
      </div>
    </div>
  );
}
