import { useEffect, useState } from 'react';
import { clockLabel, parseClock } from '../time';

/**
 * A 12-hour time box. `value`/`onChange` use "HH:mm"; the person sees and types "9:30am", "930p", "21:30", etc.
 * onChange fires only with a complete, valid time (on blur or Enter), so half-typed input never leaks out.
 */
export function TimeInput({ value, onChange, required, className }: {
  value: string; onChange: (v: string) => void; required?: boolean; className?: string;
}) {
  const [text, setText] = useState(() => clockLabel(value));
  const [bad, setBad] = useState(false);

  useEffect(() => { setText(clockLabel(value)); setBad(false); }, [value]);

  const commit = () => {
    if (text.trim() === '' && !required) { setBad(false); if (value) onChange(''); return; }
    const v = parseClock(text, value);
    if (!v) { setBad(true); return; }
    setBad(false);
    setText(clockLabel(v));
    if (v !== value) onChange(v);
  };

  return (
    <input
      type="text"
      inputMode="text"
      className={`time-input ${bad ? 'invalid' : ''} ${className ?? ''}`}
      value={text}
      placeholder="9:00am"
      required={required}
      aria-invalid={bad}
      title={bad ? 'Try something like 9:30am, 2pm or 14:00' : undefined}
      onChange={(e) => { setText(e.target.value); setBad(false); }}
      onBlur={commit}
      onKeyDown={(e) => { if (e.key === 'Enter') { e.preventDefault(); commit(); } }}
    />
  );
}
