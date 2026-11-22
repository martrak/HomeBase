import { Check, ChevronDown, KeyRound } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import { api, type HouseholdChoice } from '../../api';
import { auth } from '../../auth';
import { errorText, useApp } from '../../state';
import './HouseholdSwitcher.css';

const roleLabel: Record<HouseholdChoice['role'], string> = { owner: 'owner', adult: 'adult', viewer: 'view only' };

/**
 * The household's name in the top bar, which opens the households this account is in: pick one to switch this
 * device to it, or join another with an invite code (under Settings → Account).
 */
export function HouseholdSwitcher() {
  const app = useApp();
  const { householdName } = app.boot.settings;
  const [open, setOpen] = useState(false);
  const [households, setHouseholds] = useState<HouseholdChoice[] | null>(null);
  const root = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (!open) return;
    api.households().then(setHouseholds).catch((e) => app.toast(errorText(e), 'error'));
    const away = (e: PointerEvent) => { if (!root.current?.contains(e.target as Node)) setOpen(false); };
    const esc = (e: KeyboardEvent) => { if (e.key === 'Escape') setOpen(false); };
    document.addEventListener('pointerdown', away);
    document.addEventListener('keydown', esc);
    return () => { document.removeEventListener('pointerdown', away); document.removeEventListener('keydown', esc); };
  }, [open]); // eslint-disable-line react-hooks/exhaustive-deps

  const current = app.boot.householdId;
  return (
    <div className="hh-switch" ref={root}>
      <button className="brand" title={`${householdName}: switch household`} aria-haspopup="menu" aria-expanded={open} onClick={() => setOpen((o) => !o)}>
        <svg viewBox="0 0 24 24" aria-hidden="true"><path fill="currentColor" d="M12 2.6 22 11h-2.6v10h-5.2v-6.2H9.8V21H4.6V11H2z" /></svg>
        <span>{householdName}</span>
        <ChevronDown className="hh-chevron" aria-hidden />
      </button>
      {open && (
        <div className="hh-menu" role="menu">
          {households === null && <div className="hh-note muted small">Loading…</div>}
          {households?.map((h) => (
            <button key={h.householdId} role="menuitemradio" aria-checked={h.householdId === current} className="menu-item hh-item"
              onClick={() => { if (h.householdId === current) setOpen(false); else auth.switchHousehold(h.householdId); }}>
              <span className="hh-check">{h.householdId === current && <Check aria-hidden />}</span>
              <span className="hh-name">{h.householdId === current ? householdName : h.name}</span>
              <span className="muted small">{roleLabel[h.role]}</span>
            </button>
          ))}
          <div className="hh-sep" />
          <button role="menuitem" className="menu-item hh-item" onClick={() => { setOpen(false); app.openSettings('account'); }}>
            <span className="hh-check"><KeyRound aria-hidden /></span>
            <span className="hh-name">Join with an invite code…</span>
          </button>
        </div>
      )}
    </div>
  );
}
