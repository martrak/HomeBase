import type { Scope } from './eventForm';

const options: { scope: Scope; label: string }[] = [
  { scope: 'occurrence', label: 'This day only' },
  { scope: 'following', label: 'This and following' },
  { scope: 'series', label: 'All of them' },
];

/** For a repeating event: which occurrences a change or delete applies to. */
export function ScopeFields({ scope, onChange }: { scope: Scope; onChange: (s: Scope) => void }) {
  return (
    <fieldset className="scope">
      <legend>This is a repeating event. Apply changes to</legend>
      {options.map((o) => (
        <label key={o.scope} className="check"><input type="radio" checked={scope === o.scope} onChange={() => onChange(o.scope)} /> {o.label}</label>
      ))}
    </fieldset>
  );
}
