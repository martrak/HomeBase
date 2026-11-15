import { useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { clockLabel, fromMinutes, suggestTimes, toMinutes } from '../time';

function lengthLabel(mins: number): string {
  if (mins < 60) return `${mins} min`;
  const h = Math.floor(mins / 60);
  const m = mins % 60;
  return m ? `${h} hr ${m} min` : `${h} hr${h === 1 ? '' : 's'}`;
}

interface Option { v: string; label: string; hint?: string }

/**
 * 12-hour time picker. Focus it for a scrollable list of times, or type: every keystroke narrows the list to
 * what the text could mean ("3" → 3pm, 3:15pm… then 3am…), and the top match is what Enter, Tab or clicking
 * away accepts, so there is never a hidden guess. `value`/`onChange` use "HH:mm". With `from` (a start time),
 * options run on from it and show their length, like an end-time picker.
 *
 * Keys: ↑/↓ move, PgUp/PgDn jump an hour, Enter/Tab accept, Esc puts the old time back.
 */
export function TimeInput({ value, onChange, required, className, from, step = 15, 'aria-label': ariaLabel }: {
  value: string; onChange: (v: string) => void; required?: boolean; className?: string; from?: string; step?: number;
  'aria-label'?: string;
}) {
  const id = useId();
  const input = useRef<HTMLInputElement>(null);
  const list = useRef<HTMLUListElement>(null);
  const justFocused = useRef(false);
  const skipSettle = useRef(false);
  const touch = useRef(false); // last interaction was a finger, not a mouse
  const [text, setText] = useState(() => clockLabel(value));
  const [typed, setTyped] = useState(false);
  const [open, setOpen] = useState(false);
  const [active, setActive] = useState(-1);
  const [keyed, setKeyed] = useState(false); // the highlight was moved with the keyboard
  const [error, setError] = useState<string | null>(null);
  const [pos, setPos] = useState<{ left: number; top: number; maxHeight: number; minWidth: number; up: boolean } | null>(null);

  useEffect(() => { setText(clockLabel(value)); setTyped(false); setError(null); }, [value]);
  useEffect(() => { input.current?.setCustomValidity(error ?? ''); }, [error]);

  const hint = (v: string) => (from ? lengthLabel((toMinutes(v) - toMinutes(from) + 1440) % 1440 || 1440) : undefined);

  const all = useMemo<Option[]>(() => {
    const out: Option[] = [];
    if (from) {
      const base = toMinutes(from);
      for (let d = step; d < 1440; d += step) {
        const v = fromMinutes(base + d);
        out.push({ v, label: clockLabel(v), hint: hint(v) });
      }
    } else {
      for (let m = 0; m < 1440; m += step) out.push({ v: fromMinutes(m), label: clockLabel(fromMinutes(m)) });
    }
    return out;
  }, [from, step]); // eslint-disable-line react-hooks/exhaustive-deps

  const matches = useMemo<Option[]>(
    () => (typed ? suggestTimes(text, { from, step }).map((v) => ({ v, label: clockLabel(v), hint: hint(v) })) : all),
    [typed, text, from, step, all], // eslint-disable-line react-hooks/exhaustive-deps
  );

  // Where the highlight starts: the top match while typing, else the current value (or the next slot after it).
  useEffect(() => {
    if (!open) return;
    if (typed) { setActive(matches.length ? 0 : -1); return; }
    let i = all.findIndex((o) => o.v === value);
    if (i < 0 && value) {
      const key = (v: string) => (from ? (toMinutes(v) - toMinutes(from) + 1440) % 1440 : toMinutes(v));
      i = all.findIndex((o) => key(o.v) >= key(value));
    }
    if (i < 0) i = from ? 3 : all.findIndex((o) => o.v === '09:00');
    setActive(i);
    setKeyed(false);
    requestAnimationFrame(() => {
      const el = document.getElementById(`${id}-opt-${i}`);
      if (el && list.current) list.current.scrollTop = el.offsetTop - list.current.clientHeight / 2 + el.clientHeight / 2;
    });
  }, [open, typed, matches]); // eslint-disable-line react-hooks/exhaustive-deps

  useEffect(() => {
    if (open && active >= 0) document.getElementById(`${id}-opt-${active}`)?.scrollIntoView({ block: 'nearest' });
  }, [active, open]);

  // Float the list over everything (the sheet scrolls and would clip it); open upward when there's no room below.
  useLayoutEffect(() => {
    if (!open) { setPos(null); return; }
    const place = () => {
      const r = input.current?.getBoundingClientRect();
      if (!r) return;
      // On iPhone the keyboard shrinks only the *visual* viewport; measure against that so the list isn't hidden under it.
      const vv = window.visualViewport;
      const visTop = vv ? vv.offsetTop : 0;
      const visBottom = vv ? vv.offsetTop + vv.height : window.innerHeight;
      const visRight = vv ? vv.offsetLeft + vv.width : window.innerWidth;
      const below = visBottom - r.bottom - 8;
      const above = r.top - visTop - 8;
      const up = below < 180 && above > below;
      setPos({
        left: Math.max(8, Math.min(r.left, visRight - 220)),
        minWidth: r.width,
        maxHeight: Math.max(120, Math.min(280, (up ? above : below) - 4)),
        top: up ? r.top - 4 : r.bottom + 4,
        up,
      });
    };
    place();
    const vv = window.visualViewport;
    window.addEventListener('resize', place);
    window.addEventListener('scroll', place, true);
    vv?.addEventListener('resize', place);
    vv?.addEventListener('scroll', place);
    return () => {
      window.removeEventListener('resize', place);
      window.removeEventListener('scroll', place, true);
      vv?.removeEventListener('resize', place);
      vv?.removeEventListener('scroll', place);
    };
  }, [open]);

  const accept = (v: string) => {
    setOpen(false);
    setTyped(false);
    setError(null);
    setText(clockLabel(v));
    if (v !== value) onChange(v);
    // On a phone, picking a time is the end of the job: put the keyboard away.
    if (touch.current && document.activeElement === input.current) { skipSettle.current = true; input.current?.blur(); }
  };

  const revert = () => { setText(clockLabel(value)); setTyped(false); setError(null); };

  // Clicking away or tabbing out: take the highlighted match if they typed (or arrowed to) something.
  const settle = () => {
    setOpen(false);
    if (skipSettle.current) { skipSettle.current = false; return; }
    if (keyed && active >= 0 && matches[active]) { accept(matches[active].v); return; }
    if (!typed) { revert(); return; }
    if (text.trim() === '') {
      if (required) { revert(); return; }
      setTyped(false); setError(null); if (value) onChange(''); return;
    }
    if (matches[active]) { accept(matches[active].v); return; }
    setError(`"${text.trim()}" isn't a time — try 9:30am, 2pm or 1430`);
  };

  const move = (delta: number) => {
    if (!open) { setOpen(true); return; }
    setKeyed(true);
    setActive((i) => Math.max(0, Math.min(matches.length - 1, (i < 0 ? 0 : i) + delta)));
  };

  const onKeyDown = (e: React.KeyboardEvent) => {
    const perHour = Math.round(60 / step);
    switch (e.key) {
      case 'ArrowDown': e.preventDefault(); move(1); break;
      case 'ArrowUp': e.preventDefault(); move(-1); break;
      case 'PageDown': e.preventDefault(); move(typed ? matches.length : perHour); break;
      case 'PageUp': e.preventDefault(); move(typed ? -matches.length : -perHour); break;
      case 'Enter':
        e.preventDefault();
        if (open && active >= 0 && matches[active] && (typed || keyed)) accept(matches[active].v);
        else if (typed) settle();
        else setOpen((o) => !o);
        break;
      case 'Escape':
        if (open || typed) { e.preventDefault(); e.stopPropagation(); setOpen(false); revert(); }
        break;
    }
  };

  const listId = `${id}-list`;
  const activeId = open && active >= 0 ? `${id}-opt-${active}` : undefined;
  const preview = typed && matches[active] ? matches[active] : null;

  return (
    <span className={`time-picker ${className ?? ''}`}>
      <span className="time-field">
        <input
          ref={input}
          type="text"
          // Digits and "." on the iPhone keypad; am/pm comes from tapping a suggestion.
          inputMode="decimal"
          enterKeyHint="done"
          autoComplete="off"
          spellCheck={false}
          className={`time-input ${error ? 'invalid' : ''}`}
          value={text}
          placeholder="Time"
          required={required}
          role="combobox"
          aria-label={ariaLabel}
          aria-expanded={open}
          aria-controls={listId}
          aria-autocomplete="list"
          aria-activedescendant={activeId}
          aria-invalid={!!error}
          onFocus={(e) => {
            const el = e.target;
            el.select();
            // iOS Safari ignores select() during focus; redo it once the keyboard is up.
            setTimeout(() => { if (document.activeElement === el) el.setSelectionRange(0, el.value.length); }, 0);
            justFocused.current = true;
            setOpen(true);
          }}
          onPointerDown={(e) => { touch.current = e.pointerType !== 'mouse'; }}
          // Keep the select-all from focus: otherwise the mouseup drops a caret and typing appends to the old time.
          onMouseUp={(e) => { if (justFocused.current) { e.preventDefault(); justFocused.current = false; } }}
          onMouseDown={() => { justFocused.current = false; if (document.activeElement === input.current) setOpen((o) => !o); }}
          onChange={(e) => { setText(e.target.value); setTyped(true); setKeyed(false); setError(null); setOpen(true); }}
          onBlur={settle}
          onKeyDown={onKeyDown}
        />
        <span className="time-caret" aria-hidden>▾</span>
      </span>
      {error && <span className="time-error" role="alert">{error}</span>}
      {open && pos && createPortal(
        <ul className={`time-list ${pos.up ? 'up' : ''}`} id={listId} role="listbox" ref={list}
          style={{ left: pos.left, top: pos.top, maxHeight: pos.maxHeight, minWidth: pos.minWidth }}
          onMouseDown={(e) => e.preventDefault()}
          onPointerDown={(e) => { touch.current = e.pointerType !== 'mouse'; }}>
          {typed && preview && <li className="time-list-head" aria-hidden>Press Enter for {preview.label}</li>}
          {typed && matches.length === 0 && <li className="time-list-head empty" aria-hidden>No time matches "{text.trim()}"</li>}
          {matches.map((o, i) => (
            <li key={o.v} id={`${id}-opt-${i}`} role="option" aria-selected={i === active}
              className={[i === active && 'active', o.v === value && 'current', !typed && o.v.endsWith(':00') && 'hour'].filter(Boolean).join(' ')}
              onPointerMove={(e) => { if (e.pointerType === 'mouse' && active !== i) { setActive(i); setKeyed(false); } }} onClick={() => accept(o.v)}>
              <span className="t">{o.label}</span>
              {o.hint && <span className="len">{o.hint}</span>}
              {o.v === value && <span className="tick" aria-hidden>✓</span>}
            </li>
          ))}
        </ul>,
        document.body,
      )}
    </span>
  );
}
