import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { api, type Agenda as AgendaData, type Holiday, type Occ, type Problem, type Today } from '../api';
import { errorText, useApp } from '../state';
import { addDays, dateKey, dayLabel, isoWeek, longDayLabel, monthLabel, overlapsDay, parse, range, relativeDays, startOfDay, timeStr } from '../time';
import { MemberChips } from './Chips';
import { HolidaySheet } from './HolidaySheet';
import { problemPrompt } from '../App';
import { dismissSuggestion, dismissedSuggestions, usHolidays } from '../holidays';

type Item =
  | { type: 'event'; key: string; sort: number; occ: Occ; ghost?: string; removed?: string }
  | { type: 'problem'; key: string; sort: number; problem: Problem }
  | { type: 'free'; key: string; sort: number; start: string; end: string };

const kindLabel: Record<string, string> = {
  overlap: 'Overlap', travel_infeasible: 'Not enough travel time', care_gap: 'Care gap', ride_gap: 'Ride gap', caregiver_overlap: 'Caregiver double-booked',
};

export function Agenda({ narrow, assistantCollapsed, onToggleAssistant }: { narrow: boolean; assistantCollapsed: boolean; onToggleAssistant: () => void }) {
  const app = useApp();
  const { boot, version } = app;
  const today = useMemo(() => startOfDay(parse(boot.now)), [boot.now]);
  const [from, setFrom] = useState(today);
  const [to, setTo] = useState(() => addDays(today, 42));
  const [data, setData] = useState<AgendaData | null>(null);
  const [loading, setLoading] = useState(false);
  const [filter, setFilter] = useState<string[]>([]);
  const [problemsOnly, setProblemsOnly] = useState(false);
  const [hideEmpty, setHideEmpty] = useState(() => { try { return localStorage.getItem('hb.hideEmpty') === '1'; } catch { return false; } });
  const [freeMinutes, setFreeMinutes] = useState(0);
  const [freeSlots, setFreeSlots] = useState<{ start: string; end: string }[]>([]);
  const [highlight, setHighlight] = useState<{ ids: Set<string>; slots: { start: string; end: string }[] }>({ ids: new Set(), slots: [] });
  const [pendingScroll, setPendingScroll] = useState<string | null>(dateKey(today));
  const [todayInfo, setTodayInfo] = useState<Today | null>(null);
  const [holidayEdit, setHolidayEdit] = useState<Partial<Holiday> | null>(null);
  const [dismissed, setDismissed] = useState(dismissedSuggestions);
  const scroller = useRef<HTMLDivElement>(null);
  const dayRefs = useRef(new Map<string, HTMLElement>());
  const keepScroll = useRef<number | null>(null);

  const family = boot.members.filter((m) => m.role !== 'caregiver');

  useEffect(() => {
    let cancelled = false;
    setLoading(true);
    api.agenda(dateKey(from), dateKey(to))
      .then((d) => { if (!cancelled) setData(d); })
      .catch((e) => app.toast(errorText(e), 'error'))
      .finally(() => { if (!cancelled) setLoading(false); });
    return () => { cancelled = true; };
  }, [from, to, version]); // eslint-disable-line react-hooks/exhaustive-deps

  useEffect(() => {
    api.today().then(setTodayInfo).catch(() => {});
    const t = window.setInterval(() => api.today().then(setTodayInfo).catch(() => {}), 60000);
    return () => window.clearInterval(t);
  }, [version]);

  useEffect(() => {
    if (!freeMinutes) { setFreeSlots([]); return; }
    const members = filter.length > 0 ? filter : family.map((m) => m.id);
    api.freeTime(members, `${dateKey(from)}T00:00:00`, `${dateKey(to)}T00:00:00`, freeMinutes)
      .then((r) => setFreeSlots(r.slots))
      .catch((e) => app.toast(errorText(e), 'error'));
  }, [freeMinutes, filter, from, to, version]); // eslint-disable-line react-hooks/exhaustive-deps

  const scrollToDate = useCallback((key: string) => {
    const d = parse(key);
    if (d < from) setFrom(addDays(d, -7));
    if (d >= to) setTo(addDays(d, 28));
    setPendingScroll(key);
  }, [from, to]);

  // Commands from Claude's UI tools.
  useEffect(() => app.onUi((cmd) => {
    if (cmd.type === 'show_date') scrollToDate(cmd.payload.date);
    if (cmd.type === 'set_filter') setFilter(cmd.payload.members);
    if (cmd.type === 'highlight') {
      setHighlight({ ids: new Set(cmd.payload.eventIds), slots: cmd.payload.slots });
      const first = cmd.payload.slots[0]?.start ?? data?.occurrences.find((o) => cmd.payload.eventIds.includes(o.id) || cmd.payload.eventIds.includes(o.eventId))?.start;
      if (first) scrollToDate(first.slice(0, 10));
      window.setTimeout(() => setHighlight({ ids: new Set(), slots: [] }), 20000);
    }
  }), [app, scrollToDate, data]);

  useLayoutEffect(() => {
    if (pendingScroll && data) {
      const el = dayRefs.current.get(pendingScroll);
      if (el) {
        el.scrollIntoView({ block: 'start' });
        setPendingScroll(null);
      }
    }
    if (keepScroll.current !== null && scroller.current) {
      scroller.current.scrollTop += scroller.current.scrollHeight - keepScroll.current;
      keepScroll.current = null;
    }
  });

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      const t = e.target as HTMLElement;
      if (t.closest('input, textarea, select, .xterm, [contenteditable]')) return;
      if (e.key === 't' || e.key === 'T') scrollToDate(dateKey(today));
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [scrollToDate, today]);

  const onScroll = () => {
    const el = scroller.current;
    if (!el || loading) return;
    if (el.scrollHeight - el.scrollTop - el.clientHeight < 800 && (to.getTime() - from.getTime()) / 86400000 < 380) setTo((t) => addDays(t, 28));
  };

  const loadEarlier = () => {
    keepScroll.current = scroller.current?.scrollHeight ?? null;
    setFrom((f) => addDays(f, -28));
  };

  const days = useMemo(() => {
    const list: Date[] = [];
    for (let d = from; d < to; d = addDays(d, 1)) list.push(d);
    return list;
  }, [from, to]);

  const visible = (members: string[]) => filter.length === 0 || members.some((m) => filter.includes(m));

  const conflictIds = useMemo(() => {
    const s = new Set<string>();
    data?.problems.filter((p) => p.kind !== 'care_gap' && p.kind !== 'ride_gap' && !p.resolved).forEach((p) => p.occurrenceIds.forEach((id) => s.add(id)));
    return s;
  }, [data]);

  const removed = useMemo(() => new Map((data?.ghosts ?? []).filter((g) => g.change === 'remove').map((g) => [g.occurrence.id, g.proposalId])), [data]);

  const itemsFor = (day: Date): Item[] => {
    if (!data) return [];
    const items: Item[] = [];
    const ds = startOfDay(day).getTime();
    const sortOf = (start: string, allDay: boolean) => (allDay ? -1 : Math.max(parse(start).getTime(), ds));
    for (const o of data.occurrences) {
      if (!overlapsDay(o.start, o.end, day) || !visible(o.members) || caregiverOnly(o)) continue;
      items.push({ type: 'event', key: o.id, sort: sortOf(o.start, o.allDay), occ: o, removed: removed.get(o.id) });
    }
    for (const g of data.ghosts) {
      if (g.change !== 'add' || !overlapsDay(g.occurrence.start, g.occurrence.end, day) || !visible(g.occurrence.members)) continue;
      items.push({ type: 'event', key: `ghost-${g.proposalId}-${g.occurrence.id}`, sort: sortOf(g.occurrence.start, g.occurrence.allDay), occ: g.occurrence, ghost: g.proposalId });
    }
    for (const p of data.problems) {
      if (!overlapsDay(p.start, p.end, day) || !visible(p.members)) continue;
      items.push({ type: 'problem', key: `p-${p.kind}-${p.start}-${p.members.join()}-${p.leg ?? ''}`, sort: sortOf(p.start, false) + 1, problem: p });
    }
    for (const s of freeSlots) {
      if (!overlapsDay(s.start, s.end, day)) continue;
      items.push({ type: 'free', key: `f-${s.start}`, sort: sortOf(s.start, false) + 2, start: s.start, end: s.end });
    }
    return items.sort((a, b) => a.sort - b.sort);
  };

  // Events with only caregivers in them just say when a caregiver can't help: a quiet line, not a full row.
  const caregiverOnly = (o: Occ) => o.members.length > 0 && o.members.every((id) => app.member(id)?.role === 'caregiver');
  const caregiverBusyFor = (day: Date) => (filter.length > 0 || !data ? [] : data.occurrences.filter((o) => caregiverOnly(o) && overlapsDay(o.start, o.end, day)));

  const holidaysFor = (key: string) => (data?.holidays ?? []).filter((h) => h.start <= key && h.end >= key);

  // US holidays not yet entered, offered as a one-tap suggestion on their day.
  const suggestions = useMemo(() => {
    const map = new Map<string, string>();
    for (let y = from.getFullYear(); y <= to.getFullYear(); y++) for (const s of usHolidays(y)) map.set(s.date, s.name);
    return map;
  }, [from, to]);

  // Holidays in the next three weeks nobody has set up yet: easy to miss in the day list, so asked up top.
  const unsetSoon = useMemo(() => {
    if (!data) return [];
    const list: { date: string; name: string }[] = [];
    for (let i = 0; i <= 21; i++) {
      const key = dateKey(addDays(today, i));
      const name = suggestions.get(key);
      if (name && !dismissed.has(key) && !(data.holidays ?? []).some((h) => h.start <= key && h.end >= key)) list.push({ date: key, name });
    }
    return list;
  }, [data, suggestions, dismissed, today]);

  const importantFor = (day: Date) => (data?.important ?? []).filter((d) => dateKey(parse(d.date)) === dateKey(day) && d.kind === 'birthday');

  const highlightSlot = (start: string, end: string) =>
    highlight.slots.some((s) => parse(s.start) < parse(end) && parse(s.end) > parse(start));

  let lastMonth = -1;
  let lastWeek = -1;

  return (
    <div className="agenda">
      <header className="topbar">
        <div className="brand" title={boot.settings.householdName}>🏠 <span>{boot.settings.householdName}</span></div>
        <button className="btn" onClick={() => scrollToDate(dateKey(today))} title="Jump to today (T)">Today</button>
        <input className="date-jump" type="date" aria-label="Jump to date" onChange={(e) => e.target.value && scrollToDate(e.target.value)} />
        <button className="btn primary" onClick={() => app.openSheet({ mode: 'new', draft: { start: `${dateKey(today)}T09:00:00` } })}>+ Event</button>
        <span className="spacer" />
        {!narrow && <button className="btn ghost" onClick={onToggleAssistant}>{assistantCollapsed ? '◧ Show assistant' : '◨ Hide assistant'}</button>}
        <button className="btn ghost" onClick={() => app.openSettings()} title="Settings">⚙</button>
      </header>

      <div className="filters">
        <button className={`fchip ${filter.length === 0 ? 'on' : ''}`} onClick={() => setFilter([])}>Everyone</button>
        {family.map((m) => (
          <button key={m.id} className={`fchip ${filter.includes(m.id) ? 'on' : ''}`} style={{ ['--c' as string]: m.color }}
            onClick={() => setFilter((f) => (f.includes(m.id) ? f.filter((x) => x !== m.id) : [...f, m.id]))}>
            <span className="dot">{m.name.slice(0, 1)}</span>{m.name}
          </button>
        ))}
        <span className="spacer" />
        <label className="toggle"><input type="checkbox" checked={problemsOnly} onChange={(e) => setProblemsOnly(e.target.checked)} /> Problems only</label>
        <label className="toggle"><input type="checkbox" checked={hideEmpty} onChange={(e) => { setHideEmpty(e.target.checked); try { localStorage.setItem('hb.hideEmpty', e.target.checked ? '1' : '0'); } catch { /* ignore */ } }} /> Hide empty days</label>
        <select className="free-select" value={freeMinutes} onChange={(e) => setFreeMinutes(Number(e.target.value))} title={filter.length ? 'Free time for the selected members' : 'Free time for everyone'}>
          <option value={0}>Free time: off</option>
          <option value={30}>Free ≥ 30 min</option>
          <option value={60}>Free ≥ 1 h</option>
          <option value={120}>Free ≥ 2 h</option>
          <option value={240}>Free ≥ 4 h</option>
        </select>
      </div>

      <TodayStrip info={todayInfo} onJump={scrollToDate} />

      {unsetSoon.length > 0 && (
        <div className="holiday-prompt" role="status">
          <div className="hp-title">🗓 Coming up: who's off?</div>
          {unsetSoon.map((s) => {
            const d = parse(s.date);
            const days = Math.round((d.getTime() - today.getTime()) / 86400000);
            return (
              <div key={s.date} className="hp-line">
                <button className="link hp-name" onClick={() => scrollToDate(s.date)}>{s.name}</button>
                <span className="muted">{dayLabel(d)} · {relativeDays(days)}</span>
                <span className="spacer" />
                <button className="btn small primary" onClick={() => setHolidayEdit({ name: s.name, start: s.date, end: s.date })}>Set up…</button>
                <button className="btn small ghost" onClick={() => { dismissSuggestion(s.date); setDismissed(dismissedSuggestions()); }}>Not off</button>
              </div>
            );
          })}
        </div>
      )}

      <div className="days" ref={scroller} onScroll={onScroll}>
        <button className="earlier" onClick={loadEarlier}>↑ Show earlier days</button>
        {days.map((day) => {
          const key = dateKey(day);
          const items = itemsFor(day);
          const birthdays = importantFor(day);
          const holidays = holidaysFor(key);
          const caregiverBusy = caregiverBusyFor(day);
          const suggestion = holidays.length === 0 && !dismissed.has(key) && day >= today ? suggestions.get(key) : undefined;
          const hasProblem = items.some((i) => i.type === 'problem' && !i.problem.resolved);
          const empty = items.length === 0 && birthdays.length === 0 && holidays.length === 0 && caregiverBusy.length === 0;
          const isToday = key === dateKey(today);
          if (!isToday && ((problemsOnly && !hasProblem) || (hideEmpty && empty))) return null;
          const month = day.getMonth();
          const week = isoWeek(day);
          const headers: React.ReactNode[] = [];
          if (month !== lastMonth) { headers.push(<div className="sep month" key={`m${key}`}>{monthLabel(day)}</div>); lastMonth = month; lastWeek = week; }
          else if (week !== lastWeek && day.getDay() === 1) { headers.push(<div className="sep week" key={`w${key}`}>Week {week}</div>); lastWeek = week; }
          return (
            <section key={key} ref={(el) => { if (el) dayRefs.current.set(key, el); else dayRefs.current.delete(key); }}
              className={`day ${isToday ? 'today' : ''} ${empty ? 'empty' : ''} ${day < today ? 'past' : ''}`}>
              {headers}
              <h3 className="day-head" onClick={() => app.openSheet({ mode: 'new', draft: { start: `${key}T09:00:00` } })} title="Add an event on this day">
                <span>{isToday ? `Today · ${longDayLabel(day)}` : dayLabel(day)}</span>
                {birthdays.map((b) => <span key={b.title} className="bday">🎂 {b.title}</span>)}
                {empty && !suggestion && <span className="nothing">nothing planned</span>}
                <button className="day-off-btn" title="Add a holiday or day off"
                  onClick={(e) => { e.stopPropagation(); setHolidayEdit({ start: key, end: key }); }}>+ Day off</button>
              </h3>
              {holidays.map((h) => <HolidayBand key={h.id} holiday={h} onEdit={() => setHolidayEdit(h)} />)}
              {caregiverBusy.length > 0 && (
                <div className="carer-busy">
                  <span className="carer-label">Unavailable:</span>
                  {caregiverBusy.map((o) => (
                    <button key={o.id} className="carer-item" onClick={() => app.openSheet({ mode: 'edit', occurrence: o })} title="Edit">
                      {o.members.map((id) => app.member(id)?.name ?? id).join(', ')} {o.allDay ? range(o.start, o.end, true).replace('All day', 'all day') : range(o.start, o.end)}
                      {o.title && <span className="muted"> ({o.title})</span>}
                    </button>
                  ))}
                </div>
              )}
              {suggestion && (
                <div className="holiday-suggest">
                  <span>🗓 {suggestion}</span>
                  <button className="btn small" onClick={() => setHolidayEdit({ name: suggestion, start: key, end: key })}>Add as day off…</button>
                  <button className="link small" onClick={() => { dismissSuggestion(key); setDismissed(dismissedSuggestions()); }}>Not off</button>
                </div>
              )}
              {items.map((item) => {
                if (item.type === 'event') return (
                  <EventRow key={item.key} occ={item.occ} ghost={item.ghost} removed={item.removed}
                    conflict={conflictIds.has(item.occ.id)} highlighted={highlight.ids.has(item.occ.id) || highlight.ids.has(item.occ.eventId)} />
                );
                if (item.type === 'problem') return <ProblemBand key={item.key} problem={item.problem}
                  recurring={item.problem.occurrenceIds.some((id) => data?.occurrences.find((o) => o.id === id)?.recurring)} />;
                return (
                  <div key={item.key} className={`free ${highlightSlot(item.start, item.end) ? 'hl' : ''}`}>
                    Free {timeStr(parse(item.start))}–{timeStr(parse(item.end))}
                    <span className="muted"> · {filter.length ? filter.map((f) => app.member(f)?.name).join(', ') : 'everyone'}</span>
                  </div>
                );
              })}
              {highlight.slots.filter((s) => overlapsDay(s.start, s.end, day) && !freeSlots.length).map((s) => (
                <div key={s.start} className="free hl">Suggested {timeStr(parse(s.start))}–{timeStr(parse(s.end))}</div>
              ))}
            </section>
          );
        })}
        {holidayEdit && <HolidaySheet holiday={holidayEdit} onClose={() => setHolidayEdit(null)} />}
        <div className="more">{loading ? 'Loading…' : (to.getTime() - from.getTime()) / 86400000 >= 380 ? 'Use the date picker to go further.' : ''}</div>
      </div>
    </div>
  );
}

function TodayStrip({ info, onJump }: { info: Today | null; onJump: (date: string) => void }) {
  const app = useApp();
  if (!info) return <div className="today-strip" />;
  const now = parse(info.now);
  const next = info.today.filter((o) => !o.allDay && parse(o.end) > now).slice(0, 3);
  const open = info.problems.filter((p) => p.kind === 'care_gap' || p.kind === 'ride_gap');
  const conflicts = info.problems.filter((p) => p.kind !== 'care_gap' && p.kind !== 'ride_gap');
  return (
    <div className="today-strip">
      <div className="ts-block">
        <div className="ts-title">{longDayLabel(now)}</div>
        {next.length === 0 ? <div className="muted">Nothing else today</div> : next.map((o) => (
          <div key={o.id} className="ts-line" onClick={() => app.openSheet({ mode: 'edit', occurrence: o })}>
            <b>{timeStr(parse(o.start))}</b> {o.title} <MemberChips ids={o.members} />
            {o.leaveBy && <span className="leave">leave {timeStr(parse(o.leaveBy))}</span>}
          </div>
        ))}
      </div>
      <div className="ts-block">
        <div className="ts-title">Coming up</div>
        {info.important.length === 0 ? <div className="muted">No important dates soon</div> : info.important.slice(0, 4).map((d) => (
          <div key={d.title + d.date} className="ts-line" onClick={() => onJump(d.date.slice(0, 10))}>
            {d.kind === 'birthday' ? '🎂' : '★'} {d.title} <span className="muted">{relativeDays(d.daysAway)}</span>
          </div>
        ))}
      </div>
      <div className={`ts-block ${open.length ? 'alert' : ''}`}>
        <div className="ts-title">Next 2 weeks</div>
        {open.length === 0 && conflicts.length === 0 && <div className="ok-line">✓ Kids covered, no conflicts</div>}
        {open.slice(0, 3).map((p) => (
          <div key={p.kind + p.start + p.members.join()} className="ts-line bad" onClick={() => onJump(p.start.slice(0, 10))}>
            ⚠ {dayLabel(parse(p.start))}: {p.message}
          </div>
        ))}
        {conflicts.length > 0 && <div className="ts-line warn" onClick={() => onJump(conflicts[0].start.slice(0, 10))}>{conflicts.length} conflict{conflicts.length > 1 ? 's' : ''}</div>}
      </div>
    </div>
  );
}

function HolidayBand({ holiday: h, onEdit }: { holiday: Holiday; onEdit: () => void }) {
  const app = useApp();
  const family = app.boot.members.filter((m) => m.role !== 'caregiver');
  const off = family.filter((m) => h.off.includes(m.id));
  const working = family.filter((m) => m.role === 'adult' && !h.off.includes(m.id));
  const multi = h.start !== h.end;
  return (
    <div className="holiday-band" onClick={onEdit} title="Edit who's off">
      <span className="holiday-name">🏖 {h.name}{multi && <span className="muted"> · {dayLabel(parse(h.start))} – {dayLabel(parse(h.end))}</span>}</span>
      <span className="holiday-who">
        {off.length > 0 ? <>off: <MemberChips ids={off.map((m) => m.id)} /></> : <span className="muted">nobody off</span>}
        {working.length > 0 && <span className="muted"> · working: {working.map((m) => m.name).join(', ')}</span>}
      </span>
    </div>
  );
}

function EventRow({ occ, ghost, removed, conflict, highlighted }: { occ: Occ; ghost?: string; removed?: string; conflict: boolean; highlighted: boolean }) {
  const app = useApp();
  const time = occ.allDay ? range(occ.start, occ.end, true) : range(occ.start, occ.end);
  const off = occ.holidayOff ?? [];
  const kidsGoing = occ.members.filter((m) => app.member(m)?.role === 'child' && !off.includes(m));
  // Everyone it was for is off: show it as not happening (it isn't deleted; it's back once the holiday ends).
  const skipped = off.length > 0 && kidsGoing.length === 0;
  const cls = ['event', ghost ? 'ghost' : '', removed ? 'removed' : '', skipped ? 'skipped' : '', highlighted ? 'hl' : '', occ.kind === 'care' ? 'care' : ''].join(' ');
  const open = () => {
    if (ghost || removed) { app.showAssistant(); return; }
    app.openSheet({ mode: 'edit', occurrence: occ });
  };
  return (
    <div className={cls} onClick={open} title={ghost ? 'Proposed by Claude: review it in the assistant pane' : removed ? 'Claude proposed removing this' : 'Edit'}>
      {occ.travelIn > 0 && !occ.allDay && <div className="travel-bar" style={{ ['--t' as string]: `${Math.min(occ.travelIn, 120)}` }} />}
      <div className="ev-time">{time}</div>
      <div className="ev-main">
        <div className="ev-title">
          {occ.important && <span className="star" title="Important">★</span>}
          {occ.title}
          {occ.recurring && <span className="icon" title="Repeats">↻</span>}
          {occ.supervised && <span className="tag">supervised</span>}
          {occ.kind === 'care' && <span className="tag care">care</span>}
          {occ.kidsAlong && <span className="tag">kids along</span>}
          {conflict && <span className="warn-icon" title="Conflict">⚠</span>}
          {ghost && <span className="tag proposed">proposed</span>}
          {removed && <span className="tag proposed">proposed delete</span>}
          {skipped && <span className="tag off">off for holiday</span>}
          {!skipped && off.length > 0 && <span className="tag off">{off.map((id) => app.member(id)?.name ?? id).join(', ')} off</span>}
        </div>
        <div className="ev-meta">
          <MemberChips ids={occ.members} />
          {occ.locationName && <span className="loc">📍 {occ.locationName}</span>}
          {occ.leaveBy && <span className="leave">leave by {timeStr(parse(occ.leaveBy))}</span>}
          {occ.travelUnknown && <span className="muted">travel time unknown</span>}
          {(occ.driverOut || occ.driverBack) && (
            <span className="muted">🚗 {[occ.driverOut, occ.driverBack].filter(Boolean).map((d) => app.member(d!)?.name).filter((v, i, a) => a.indexOf(v) === i).join(' / ')}</span>
          )}
        </div>
      </div>
      {!ghost && !removed && (
        <button className="ask-btn" title="Ask Claude about this event" aria-label={`Ask Claude about ${occ.title}`}
          onClick={(e) => { e.stopPropagation(); app.askAbout(occ); }}>✦ Ask</button>
      )}
    </div>
  );
}

function ProblemBand({ problem: p, recurring }: { problem: Problem; recurring: boolean }) {
  const app = useApp();
  const [noting, setNoting] = useState(false);
  const [note, setNote] = useState('');
  const [everyTime, setEveryTime] = useState(recurring);
  const [menu, setMenu] = useState(false);
  const when = `${timeStr(parse(p.start))}–${timeStr(parse(p.end))}`;
  const multiDay = dateKey(parse(p.start)) !== dateKey(parse(p.end)) && !(parse(p.end).getHours() === 0 && parse(p.end).getMinutes() === 0);
  if (p.resolved) {
    return (
      <div className="band resolved">
        ✓ {p.kind === 'care_gap' ? `Gap accepted (${when})` : `${kindLabel[p.kind]} marked fine`}: {p.resolutionNote}
        {p.acceptedGapId && <button className="link" onClick={() => api.reopenGap(p.acceptedGapId!).catch((e) => app.toast(errorText(e), 'error'))}>Reopen</button>}
        {p.acceptedProblemId && <button className="link" onClick={() => api.reopenProblem(p.acceptedProblemId!).catch((e) => app.toast(errorText(e), 'error'))}>Reopen</button>}
      </div>
    );
  }
  const isGap = p.kind === 'care_gap' || p.kind === 'ride_gap';
  const canMarkFine = p.kind !== 'care_gap' && (p.eventIds?.length ?? 0) > 0;
  const carers = p.caregivers ?? [];
  const accept = async () => {
    try {
      if (p.kind === 'care_gap') await api.acceptGap({ children: p.children, start: p.start, end: p.end, note });
      else await api.acceptProblem({ kind: p.kind, eventIds: p.eventIds ?? [], leg: p.leg, date: everyTime ? null : p.start.slice(0, 10), note });
      setNoting(false);
    } catch (e) { app.toast(errorText(e), 'error'); }
  };
  const freeCarers = carers.filter((c) => c.free);
  const close = () => setMenu(false);
  return (
    <div className={`band ${isGap ? 'gap' : 'conflict'} ${menu || noting ? 'open' : ''}`}>
      <div className="band-row">
        <div className="band-text">
          <b>{kindLabel[p.kind]}</b> · {p.message}{multiDay ? ` (${dayLabel(parse(p.start))} ${timeStr(parse(p.start))} – ${dayLabel(parse(p.end))} ${timeStr(parse(p.end))})` : ''}
          {!menu && freeCarers.length > 0 && <span className="band-hint"> · {freeCarers.map((c) => app.member(c.id)?.name ?? c.id).join(', ')} free</span>}
        </div>
        {!noting && (
          <button className="btn small band-options" aria-expanded={menu} onClick={() => setMenu((m) => !m)}>
            Options <span aria-hidden>{menu ? '▴' : '▾'}</span>
          </button>
        )}
      </div>
      {menu && (
        <div className="band-menu" role="menu">
          {p.kind === 'care_gap' && carers.length > 0 && (
            <div className="band-carers">
              {carers.map((c) => (
                <span key={c.id} className={`carer ${c.free ? 'free' : 'busy'}`}>
                  {app.member(c.id)?.name ?? c.id} {c.free ? 'is free' : `busy${c.busyWith && c.busyWith !== 'busy' ? ` (${c.busyWith})` : ''}`}
                </span>
              ))}
            </div>
          )}
          {freeCarers.map((c) => (
            <button key={c.id} role="menuitem" className="menu-item primary" onClick={() => { close(); app.planCare(p, c.id); }}>
              Book {app.member(c.id)?.name ?? c.id}<span className="muted"> · care event for this gap</span>
            </button>
          ))}
          {p.kind === 'care_gap' && (
            <button role="menuitem" className="menu-item" onClick={() => { close(); app.planCare(p); }}>Plan care…<span className="muted"> · pick who covers it</span></button>
          )}
          <button role="menuitem" className="menu-item" onClick={() => { close(); void app.askClaude(problemPrompt(p)); }}>Ask Claude<span className="muted"> · get options and proposals</span></button>
          {(p.kind === 'care_gap' || canMarkFine) && (
            <button role="menuitem" className="menu-item" onClick={() => { close(); setNoting(true); }}>It's fine…<span className="muted"> · mark it OK with a note</span></button>
          )}
        </div>
      )}
      {noting && (
        <form className="band-note" onSubmit={(e) => { e.preventDefault(); void accept(); }}>
          <input autoFocus value={note} onChange={(e) => setNote(e.target.value)}
            placeholder={p.kind === 'care_gap' ? 'Why is it fine? e.g. Mia is home by 3:30 and Anna is back at 4' : 'Why is it fine? e.g. Kristen does the pickup with Benjamin along'} />
          {canMarkFine && recurring && (
            <span className="scope-pick">
              <label className="check"><input type="radio" checked={everyTime} onChange={() => setEveryTime(true)} /> Every time</label>
              <label className="check"><input type="radio" checked={!everyTime} onChange={() => setEveryTime(false)} /> Just this day</label>
            </span>
          )}
          <button className="btn small" disabled={!note.trim()}>{p.kind === 'care_gap' ? 'Accept gap' : 'Mark fine'}</button>
          <button type="button" className="btn small ghost" onClick={() => setNoting(false)}>Cancel</button>
        </form>
      )}
    </div>
  );
}
