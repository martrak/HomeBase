import { PanelRightClose, PanelRightOpen, Settings } from 'lucide-react';
import { useApp } from '../../state';
import { dateKey } from '../../time';
import { HouseholdSwitcher } from './HouseholdSwitcher';
import './AgendaTopbar.css';

export function AgendaTopbar({ today, narrow, assistantCollapsed, onToggleAssistant, onJump }: {
  today: Date;
  narrow: boolean;
  assistantCollapsed: boolean;
  onToggleAssistant: () => void;
  onJump: (date: string) => void;
}) {
  const app = useApp();
  return (
    <header className="topbar">
      <HouseholdSwitcher />
      <button className="btn" onClick={() => onJump(dateKey(today))} title="Jump to today (T)">Today</button>
      <input className="date-jump" type="date" aria-label="Jump to date" onChange={(e) => e.target.value && onJump(e.target.value)} />
      {app.readOnly
        ? <span className="view-only-tag" title="You can look at this household's calendar, but not change it">View only</span>
        : <button className="btn primary" onClick={() => app.openSheet({ mode: 'new', draft: { start: `${dateKey(today)}T09:00:00` } })}>+ Event</button>}
      <span className="spacer" />
      {!narrow && !app.readOnly && <button className="btn ghost" onClick={onToggleAssistant}>{assistantCollapsed ? <><PanelRightOpen aria-hidden /> Show assistant</> : <><PanelRightClose aria-hidden /> Hide assistant</>}</button>}
      <button className="btn ghost" onClick={() => app.openSettings()} title="Settings" aria-label="Settings"><Settings aria-hidden /></button>
    </header>
  );
}
