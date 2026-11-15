import type { Member } from '../../api';
import './AgendaFilters.css';

/** What the agenda shows: whose events, problem days only, empty days, free-time search. */
export interface AgendaView {
  /** Member ids; empty means everyone. */
  filter: string[];
  problemsOnly: boolean;
  hideEmpty: boolean;
  /** Minimum free slot to show, in minutes; 0 is off. */
  freeMinutes: number;
}

const freeOptions: { mins: number; label: string }[] = [
  { mins: 0, label: 'Free time: off' },
  { mins: 30, label: 'Free ≥ 30 min' },
  { mins: 60, label: 'Free ≥ 1 h' },
  { mins: 120, label: 'Free ≥ 2 h' },
  { mins: 240, label: 'Free ≥ 4 h' },
];

export function AgendaFilters({ family, view, onChange }: { family: Member[]; view: AgendaView; onChange: (patch: Partial<AgendaView>) => void }) {
  const { filter } = view;
  const toggle = (id: string) => onChange({ filter: filter.includes(id) ? filter.filter((x) => x !== id) : [...filter, id] });
  return (
    <div className="filters">
      <button className={`fchip ${filter.length === 0 ? 'on' : ''}`} onClick={() => onChange({ filter: [] })}>Everyone</button>
      {family.map((m) => (
        <button key={m.id} className={`fchip ${filter.includes(m.id) ? 'on' : ''}`} style={{ ['--c' as string]: m.color }} onClick={() => toggle(m.id)}>
          <span className="dot">{m.name.slice(0, 1)}</span>{m.name}
        </button>
      ))}
      <span className="spacer" />
      <label className="toggle"><input type="checkbox" checked={view.problemsOnly} onChange={(e) => onChange({ problemsOnly: e.target.checked })} /> Problems only</label>
      <label className="toggle"><input type="checkbox" checked={view.hideEmpty} onChange={(e) => onChange({ hideEmpty: e.target.checked })} /> Hide empty days</label>
      <select className="free-select" value={view.freeMinutes} onChange={(e) => onChange({ freeMinutes: Number(e.target.value) })}
        title={filter.length ? 'Free time for the selected members' : 'Free time for everyone'}>
        {freeOptions.map((o) => <option key={o.mins} value={o.mins}>{o.label}</option>)}
      </select>
    </div>
  );
}
