import { useEffect, useMemo, useRef, useState } from 'react';
import { clockLabel, pad, parseClock } from '../time';

const toMins = (v: string) => Number(v.slice(0, 2)) * 60 + Number(v.slice(3, 5));
const fromMins = (m: number) => `${pad(Math.floor(m / 60) % 24)}:${pad(m % 60)}`;

function lengthLabel(mins: number): string {
  if (mins < 60) return `${mins} min`;
  const h = Math.round((mins / 60) * 100) / 100;
  return `${h} hr${h === 1 ? '' : 's'}`;
}

/**
 * 12-hour time picker: click for a list of times (every `step` minutes) or type one ("930p", "2pm", "14:00").
 * `value`/`onChange` use "HH:mm". With `from` (a start time), the list begins just after it and shows the
 * length of each option, like an end-time picker; times past midnight wrap around.
 */
export function TimeInput({ value, onChange, required, className, from, step = 15 }: {
  value: string; onChange: (v: string) => void; required?: boolean; className?: string; from?: string; step?: number;
}) {
  const [text, setText] = useState(() => clockLabel(value));
  const [bad, setBad] = useState(false);
  const [open, setOpen] = useState(false);
  const [active, setActive] = useState(-1);
  const list = useRef<HTMLUListElement>(null);

  useEffect(() => { setText(clockLabel(value)); setBad(false); }, [value]);

  const options = useMemo(() => {
    const out: { v: string; label: string; hint?: string }[] = [];
    if (from) {
      const base = toMins(from);
      for (let d = step; d <= 24 * 60 - step; d += step) {
        const v = fromMins(base + d);
        out.push({ v, label: clockLabel(v), hint: lengthLabel(d) });
      }
    } else {
      for (let m = 0; m < 24 * 60; m += step) out.push({ v: fromMins(m), label: clockLabel(fromMins(m)) });
    }
    return out;
  }, [from, step]);

  // Highlight the current value (or the nearest option after it) and scroll it into view when opening.
  useEffect(() => {
    if (!open) return;
    let i = options.findIndex((o) => o.v === value);
    if (i < 0 && value) {
      const target = from ? (toMins(value) - toMins(from) + 1440) % 1440 : toMins(value);
      i = options.findIndex((o) => (from ? (toMins(o.v) - toMins(from) + 1440) % 1440 : toMins(o.v)) >= target);
    }
    if (i < 0) i = from ? 0 : options.findIndex((o) => o.v === '09:00');
    setActive(i);
    requestAnimationFrame(() => {
      const el = list.current?.children[i] as HTMLElement | undefined;
      if (el && list.current) list.current.scrollTop = el.offsetTop - list.current.clientHeight / 2 + el.clientHeight / 2;
    });
  }, [open]); // eslint-disable-line react-hooks/exhaustive-deps

  useEffect(() => {
    if (!open || active < 0) return;
    (list.current?.children[active] as HTMLElement | undefined)?.scrollIntoView({ block: 'nearest' });
  }, [active, open]);

  const pick = (v: string) => {
    setOpen(false);
    setBad(false);
    setText(clockLabel(v));
    if (v !== value) onChange(v);
  };

  const commit = () => {
    setOpen(false);
    if (text === clockLabel(value)) { setBad(false); return; }
    if (text.trim() === '' && !required) { setBad(false); if (value) onChange(''); return; }
    const v = parseClock(text, value || from || '');
    if (!v) { setBad(true); return; }
    pick(v);
  };

  const onKeyDown = (e: React.KeyboardEvent) => {
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      e.preventDefault();
      if (!open) { setOpen(true); return; }
      setActive((i) => Math.max(0, Math.min(options.length - 1, i + (e.key === 'ArrowDown' ? 1 : -1))));
    } else if (e.key === 'Enter') {
      e.preventDefault();
      if (open && active >= 0 && text === clockLabel(value)) pick(options[active].v);
      else commit();
    } else if (e.key === 'Escape' && open) {
      e.preventDefault();
      e.stopPropagation();
      setOpen(false);
      setText(clockLabel(value));
    }
  };

  return (
    <span className={`time-picker ${className ?? ''}`}>
      <input
        type="text"
        className={`time-input ${bad ? 'invalid' : ''}`}
        value={text}
        placeholder="9:00am"
        required={required}
        role="combobox"
        aria-expanded={open}
        aria-invalid={bad}
        title={bad ? 'Try something like 9:30am, 2pm or 14:00' : undefined}
        onFocus={(e) => { e.target.select(); setOpen(true); }}
        onClick={() => setOpen(true)}
        onChange={(e) => {
          const t = e.target.value;
          setText(t);
          setBad(false);
          setOpen(true);
          // Jump the list to what's being typed.
          const v = parseClock(t, value || from || '');
          const i = v ? options.findIndex((o) => toMins(o.v) >= toMins(v) && (!from || o.v !== from)) : -1;
          if (i >= 0) setActive(i);
        }}
        onBlur={commit}
        onKeyDown={onKeyDown}
      />
      {open && (
        <ul className="time-list" role="listbox" ref={list} onMouseDown={(e) => e.preventDefault()}>
          {options.map((o, i) => (
            <li key={o.v} role="option" aria-selected={o.v === value}
              className={`${i === active ? 'active' : ''} ${o.v === value ? 'current' : ''}`}
              onMouseEnter={() => setActive(i)} onClick={() => pick(o.v)}>
              {o.label}{o.hint && <span className="muted"> ({o.hint})</span>}
            </li>
          ))}
        </ul>
      )}
    </span>
  );
}
