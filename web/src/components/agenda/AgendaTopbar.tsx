import { PanelRightClose, PanelRightOpen, Settings } from 'lucide-react';
import { useApp } from '../../state';
import { dateKey } from '../../time';
import './AgendaTopbar.css';

export function AgendaTopbar({ today, narrow, assistantCollapsed, onToggleAssistant, onJump }: {
  today: Date;
  narrow: boolean;
  assistantCollapsed: boolean;
  onToggleAssistant: () => void;
  onJump: (date: string) => void;
}) {
  const app = useApp();
  const { householdName } = app.boot.settings;
  return (
    <header className="topbar">
      <div className="brand" title={householdName}>
        <svg viewBox="0 0 24 24" aria-hidden="true"><path fill="currentColor" d="M12 2.6 22 11h-2.6v10h-5.2v-6.2H9.8V21H4.6V11H2z" /></svg>
        <span>{householdName}</span>
      </div>
      <button className="btn" onClick={() => onJump(dateKey(today))} title="Jump to today (T)">Today</button>
      <input className="date-jump" type="date" aria-label="Jump to date" onChange={(e) => e.target.value && onJump(e.target.value)} />
      <button className="btn primary" onClick={() => app.openSheet({ mode: 'new', draft: { start: `${dateKey(today)}T09:00:00` } })}>+ Event</button>
      <span className="spacer" />
      {!narrow && <button className="btn ghost" onClick={onToggleAssistant}>{assistantCollapsed ? <><PanelRightOpen aria-hidden /> Show assistant</> : <><PanelRightClose aria-hidden /> Hide assistant</>}</button>}
      <button className="btn ghost" onClick={() => app.openSettings()} title="Settings" aria-label="Settings"><Settings aria-hidden /></button>
    </header>
  );
}
