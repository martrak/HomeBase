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
      <div className="brand" title={householdName}>🏠 <span>{householdName}</span></div>
      <button className="btn" onClick={() => onJump(dateKey(today))} title="Jump to today (T)">Today</button>
      <input className="date-jump" type="date" aria-label="Jump to date" onChange={(e) => e.target.value && onJump(e.target.value)} />
      <button className="btn primary" onClick={() => app.openSheet({ mode: 'new', draft: { start: `${dateKey(today)}T09:00:00` } })}>+ Event</button>
      <span className="spacer" />
      {!narrow && <button className="btn ghost" onClick={onToggleAssistant}>{assistantCollapsed ? '◧ Show assistant' : '◨ Hide assistant'}</button>}
      <button className="btn ghost" onClick={() => app.openSettings()} title="Settings">⚙</button>
    </header>
  );
}
