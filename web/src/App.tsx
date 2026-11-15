import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { api, ApiError, type Bootstrap, type Occ, type Problem } from './api';
import { AppContext, errorText, type AppContextValue, type SheetRequest, type UiCommand } from './state';
import { Agenda } from './components/Agenda';
import { AssistantPane } from './components/AssistantPane';
import { EventSheet } from './components/EventSheet';
import { SettingsDialog } from './components/SettingsDialog';
import { Onboarding } from './components/Onboarding';
import { stamp, parse, shortDate, timeStr } from './time';

function useNarrow(): boolean {
  const query = '(max-width: 860px)';
  const [narrow, setNarrow] = useState(() => window.matchMedia(query).matches);
  useEffect(() => {
    const mq = window.matchMedia(query);
    const on = () => setNarrow(mq.matches);
    mq.addEventListener('change', on);
    return () => mq.removeEventListener('change', on);
  }, []);
  return narrow;
}

function readNumber(key: string, fallback: number): number {
  try { const v = Number(localStorage.getItem(key)); return v > 0 ? v : fallback; } catch { return fallback; }
}

export default function App() {
  const [boot, setBoot] = useState<Bootstrap | null>(null);
  const [fatal, setFatal] = useState<string | null>(null);
  const [version, setVersion] = useState(0);
  const [sheet, setSheet] = useState<SheetRequest | null>(null);
  const [asking, setAsking] = useState<{ occ: Occ; nonce: number } | null>(null);
  const [settingsTab, setSettingsTab] = useState<string | null>(null);
  const [toasts, setToasts] = useState<{ id: number; text: string; kind: 'ok' | 'error' }[]>([]);
  const [mobileTab, setMobileTab] = useState<'calendar' | 'assistant'>('calendar');
  const [assistantWidth, setAssistantWidth] = useState(() => readNumber('hb.assistantWidth', 520));
  const [assistantCollapsed, setAssistantCollapsed] = useState(false);
  const narrow = useNarrow();
  const listeners = useRef(new Set<(c: UiCommand) => void>());

  const reloadBoot = useCallback(async () => {
    try {
      setBoot(await api.bootstrap());
    } catch (e) {
      setFatal(e instanceof ApiError && e.status === 401
        ? 'Not signed in. Open Homebase from the tray icon on the family PC, or scan the "Connect phone" code.'
        : `Can't reach Homebase: ${errorText(e)}`);
    }
  }, []);

  useEffect(() => { void reloadBoot(); }, [reloadBoot]);

  useEffect(() => {
    if (new URLSearchParams(location.search).get('pair') === '1') setSettingsTab('phone');
  }, []);

  // Live updates from the host.
  useEffect(() => {
    let timer: number | undefined;
    let bootTimer: number | undefined;
    const es = new EventSource('/api/stream');
    es.addEventListener('changed', (ev) => {
      const { entity } = JSON.parse((ev as MessageEvent).data) as { entity: string };
      window.clearTimeout(timer);
      timer = window.setTimeout(() => setVersion((v) => v + 1), 120);
      if (['member', 'place', 'settings', 'proposal'].includes(entity)) {
        window.clearTimeout(bootTimer);
        bootTimer = window.setTimeout(() => void reloadBoot(), 150);
      }
    });
    es.addEventListener('ui', (ev) => {
      const cmd = JSON.parse((ev as MessageEvent).data) as UiCommand;
      if (cmd.type === 'show_date' || cmd.type === 'highlight') setMobileTab('calendar');
      listeners.current.forEach((fn) => fn(cmd));
    });
    es.addEventListener('assistant', (ev) => {
      const state = JSON.parse((ev as MessageEvent).data);
      setBoot((b) => (b ? { ...b, assistant: state } : b));
    });
    return () => { es.close(); window.clearTimeout(timer); window.clearTimeout(bootTimer); };
  }, [reloadBoot]);

  const toast = useCallback((text: string, kind: 'ok' | 'error' = 'ok') => {
    const id = Date.now() + Math.random();
    setToasts((t) => [...t, { id, text, kind }]);
    window.setTimeout(() => setToasts((t) => t.filter((x) => x.id !== id)), kind === 'error' ? 6000 : 3500);
  }, []);

  const showAssistant = useCallback(() => {
    setMobileTab('assistant');
    setAssistantCollapsed(false);
  }, []);

  const ctx = useMemo<AppContextValue | null>(() => {
    if (!boot) return null;
    const byId = new Map(boot.members.map((m) => [m.id, m]));
    return {
      boot,
      member: (id) => byId.get(id),
      version,
      reloadBoot,
      openSheet: setSheet,
      toast,
      showAssistant,
      openSettings: (tab) => setSettingsTab(tab ?? 'household'),
      onUi: (fn) => {
        listeners.current.add(fn);
        return () => { listeners.current.delete(fn); };
      },
      asking,
      askAbout: (occ) => { setSheet(null); setAsking({ occ, nonce: Date.now() }); showAssistant(); },
      clearAsking: () => setAsking(null),
      askClaude: async (text) => {
        try {
          await api.prompt(text);
          showAssistant();
        } catch (e) {
          toast(errorText(e), 'error');
        }
      },
      planCare: (p: Problem, caregiverId?: string) => setSheet({
        mode: 'new',
        draft: {
          title: caregiverId ? `${byId.get(caregiverId)?.name ?? 'Caregiver'} has the kids` : 'Childcare', kind: 'care',
          members: caregiverId ? [caregiverId, ...p.children] : [...p.children],
          start: p.start, end: p.end,
          notes: `Covers: ${p.message}`,
        },
      }),
    };
  }, [boot, version, reloadBoot, toast, showAssistant, asking]);

  if (fatal) return <div className="fatal"><h1>Homebase</h1><p>{fatal}</p></div>;
  if (!boot || !ctx) return <div className="fatal"><p>Loading…</p></div>;

  const onboarding = !boot.settings.onboardingDone;

  const startDrag = (e: React.PointerEvent) => {
    e.preventDefault();
    const startX = e.clientX;
    const startW = assistantWidth;
    const move = (ev: PointerEvent) => {
      const w = Math.min(Math.max(startW - (ev.clientX - startX), 320), window.innerWidth - 360);
      setAssistantWidth(w);
    };
    const up = () => {
      window.removeEventListener('pointermove', move);
      window.removeEventListener('pointerup', up);
      setAssistantWidth((w) => { try { localStorage.setItem('hb.assistantWidth', String(w)); } catch { /* ignore */ } return w; });
    };
    window.addEventListener('pointermove', move);
    window.addEventListener('pointerup', up);
  };

  return (
    <AppContext.Provider value={ctx}>
      <div className={`app ${narrow ? 'narrow' : 'wide'}`}>
        {onboarding ? (
          <main className="calendar-pane"><Onboarding /></main>
        ) : (
          <main className="calendar-pane" hidden={narrow && mobileTab !== 'calendar'}>
            <Agenda narrow={narrow} assistantCollapsed={assistantCollapsed} onToggleAssistant={() => setAssistantCollapsed((c) => !c)} />
          </main>
        )}
        {!narrow && !assistantCollapsed && <div className="splitter" onPointerDown={startDrag} role="separator" aria-orientation="vertical" />}
        <aside
          className="assistant-pane"
          hidden={narrow ? mobileTab !== 'assistant' : assistantCollapsed}
          style={narrow ? undefined : { width: assistantWidth }}
        >
          <AssistantPane />
        </aside>
        {narrow && (
          <nav className="tabbar">
            <button className={mobileTab === 'calendar' ? 'on' : ''} onClick={() => setMobileTab('calendar')}>📅 Calendar</button>
            <button className={mobileTab === 'assistant' ? 'on' : ''} onClick={() => setMobileTab('assistant')}>
              💬 Assistant{boot.pending > 0 && <span className="badge">{boot.pending}</span>}
            </button>
          </nav>
        )}
        {sheet && <EventSheet request={sheet} onClose={() => setSheet(null)} />}
        {settingsTab && <SettingsDialog tab={settingsTab} onTab={setSettingsTab} onClose={() => setSettingsTab(null)} />}
        <div className="toasts">
          {toasts.map((t) => <div key={t.id} className={`toast ${t.kind}`}>{t.text}</div>)}
        </div>
      </div>
    </AppContext.Provider>
  );
}

/** Text for asking Claude about a problem. */
export function problemPrompt(p: Problem): string {
  const when = `${shortDate(p.start)} ${timeStr(parse(p.start))}–${timeStr(parse(p.end))}`;
  if (p.kind === 'care_gap') return `There's a care gap: ${p.message} on ${when} (gap ${p.start} to ${p.end}). What are our options? Propose a care plan.`;
  if (p.kind === 'ride_gap') return `Ride problem on ${when}: ${p.message}. Who could drive? Propose a fix.`;
  return `Conflict on ${when}: ${p.message}. How should we fix it?`;
}

export const nowStamp = () => stamp(new Date());
