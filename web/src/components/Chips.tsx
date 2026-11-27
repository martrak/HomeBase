import type { Member } from '../api';
import { useApp } from '../state';
import './Chips.css';

export function MemberChip({ id, label = false, uncertain = false }: { id: string; label?: boolean; uncertain?: boolean }) {
  const { member } = useApp();
  const m = member(id);
  const name = m?.name ?? id;
  return (
    <span className={`chip ${uncertain ? 'uncertain' : ''}`} title={uncertain ? `${name} (guessed)` : name} style={{ ['--c' as string]: m?.color ?? '#888' }}>
      <span className="dot">{name.slice(0, 1).toUpperCase()}</span>
      {label && <span className="chip-name">{name}</span>}
    </span>
  );
}

export function MemberChips({ ids, uncertain = [], label = false }: { ids: string[]; uncertain?: string[]; label?: boolean }) {
  return <span className="chips">{ids.map((id) => <MemberChip key={id} id={id} label={label} uncertain={uncertain.includes(id)} />)}</span>;
}

/** Toggle buttons for choosing members. */
export function MemberPicker({ members, value, onChange, roles }: {
  members: Member[]; value: string[]; onChange: (ids: string[]) => void; roles?: Member['role'][];
}) {
  const list = roles ? members.filter((m) => roles.includes(m.role)) : members;
  return (
    <div className="picker">
      {list.map((m) => {
        const on = value.includes(m.id);
        return (
          <button type="button" key={m.id} className={`pick ${on ? 'on' : ''}`} style={{ ['--c' as string]: m.color }}
            onClick={() => onChange(on ? value.filter((v) => v !== m.id) : [...value, m.id])}>
            <span className="dot">{m.name.slice(0, 1).toUpperCase()}</span>{m.name}
            {(m.role === 'caregiver' || m.role === 'friend') && <small> · {m.role}</small>}
          </button>
        );
      })}
    </div>
  );
}
