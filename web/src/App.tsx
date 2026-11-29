import { CalendarDays, MessageCircle } from 'lucide-react';
import { useCallback, useEffect, useState } from 'react';
import { api, type Bootstrap } from './api';
import { auth } from './auth';
import { SignIn } from './components/SignIn';
import { AppContext, errorText, type SheetRequest } from './state';
import { Agenda } from './components/agenda/Agenda';
import { AssistantPane } from './components/AssistantPane';
import { EventSheet } from './components/event-sheet/EventSheet';
import { SettingsDialog } from './components/settings/SettingsDialog';
import { Onboarding } from './components/Onboarding';
import { Splitter, useStoredWidth } from './components/Splitter';
import { Toasts, useToasts } from './components/Toasts';
import { uiBus } from './assistant/uiBus';
import { useAppContextValue } from './hooks/useAppContextValue';
import { useHouseholdChanges } from './hooks/useHouseholdChanges';
import { useNarrow } from './hooks/useNarrow';
import { MonthView } from './components/month/MonthView';
import { readStartPage } from './storage';
import { addDays, dateKey, parse } from './time';

const RESUME_AS_START_MS = 10 * 60 * 1000;

export default function App() {
  const [boot, setBoot] = useState<Bootstrap | null>(null);
  const [fatal, setFatal] = useState<string | null>(null);
  // 'checking' until the refresh cookie has been tried; then signed in or not.
  const [signedIn, setSignedIn] = useState<'checking' | 'in' | 'out'>('checking');
  // From the address: an invite link, a sign-in that came back with an error, or one that joined a household
  // (?household=, which this device then looks at). Read once, then cleared.
  const [invite, setInvite] = useState(() => new URLSearchParams(location.search).get('invite'));
  const [signInError] = useState(() => new URLSearchParams(location.search).get('signin_error'));
  const [joined] = useState(() => Number(new URLSearchParams(location.search).get('household')) || null);
  const [version, setVersion] = useState(0);
  const [sheet, setSheet] = useState<SheetRequest | null>(null);
  const [settingsTab, setSettingsTab] = useState<string | null>(null);
  // /#assistant opens straight to the assistant and /#grid to the calendar grid (bookmarks), and every launch opens on
  // the page this device is set to start on (Settings → Account): Home Screen icons open the manifest's start page
  // whatever address they were added from. The address follows the page.
  const [mobileTab, setMobileTab] = useState<'calendar' | 'assistant'>(() =>
    location.hash === '#assistant' || (!location.hash.match(/^#(calendar|grid)$/) && readStartPage() === 'assistant') ? 'assistant' : 'calendar');
  // The calendar as a grid of weeks, full screen with no assistant; otherwise the agenda (with the assistant beside it).
  const [grid, setGrid] = useState(() =>
    location.hash === '#grid' || (!location.hash.match(/^#(calendar|assistant)$/) && readStartPage() === 'grid'));
  const [assistantCollapsed, setAssistantCollapsed] = useState(false);
  const assistantWidth = useStoredWidth('hb.assistantWidth', 520);
  const { toasts, toast } = useToasts();
  const narrow = useNarrow();

  const reloadBoot = useCallback(async () => {
    try {
      setBoot(await api.bootstrap());
    } catch (e) {
      if (auth.session) setFatal(`Can't reach Homebase: ${errorText(e)}`);
    }
  }, []);

  useEffect(() => {
    if (invite || signInError || joined) history.replaceState(null, '', location.pathname);
    if (joined) auth.chooseHousehold(joined);
    // Signed out anywhere (sign-out, a session ended from another device): back to the sign-in screen.
    const off = auth.onChange((s) => {
      setSignedIn(s ? 'in' : 'out');
      if (!s) { setBoot(null); setSettingsTab(null); }
    });
    void auth.refresh().then((s) => setSignedIn(s && !invite ? 'in' : 'out'));
    return off;
  }, []); // eslint-disable-line react-hooks/exhaustive-deps

  useEffect(() => { if (signedIn === 'in') void reloadBoot(); }, [signedIn, reloadBoot]);

  const showAssistant = useCallback(() => {
    setGrid(false);
    setMobileTab('assistant');
    setAssistantCollapsed(false);
  }, []);

  useEffect(() => {
    const onHash = () => {
      if (location.hash === '#assistant') showAssistant();
      else if (location.hash === '#calendar') { setGrid(false); setMobileTab('calendar'); }
      else if (location.hash === '#grid') setGrid(true);
    };
    window.addEventListener('hashchange', onHash);
    return () => window.removeEventListener('hashchange', onHash);
  }, [showAssistant]);

  // iOS keeps a Home Screen app alive in the background, so tapping its icon later often resumes it where it was left
  // instead of starting it again: back after a while counts as a fresh start.
  useEffect(() => {
    let hiddenAt = 0;
    const onVisible = () => {
      if (document.hidden) { hiddenAt = Date.now(); return; }
      if (!hiddenAt || Date.now() - hiddenAt <= RESUME_AS_START_MS) return;
      const start = readStartPage();
      if (start === 'assistant') showAssistant();
      else if (start === 'grid') setGrid(true);
    };
    document.addEventListener('visibilitychange', onVisible);
    return () => document.removeEventListener('visibilitychange', onVisible);
  }, [showAssistant]);

  useEffect(() => {
    const want = grid ? '#grid' : mobileTab === 'assistant' ? '#assistant' : '';
    if (location.hash !== want && (want || /^#(calendar|assistant|grid)$/.test(location.hash)))
      history.replaceState(null, '', location.pathname + location.search + want);
  }, [mobileTab, grid]);

  // /#event=<id>: the link on each event in the phone's calendar subscription opens that event to edit. A repeating
  // event opens its next occurrence; an event that's gone just shows the calendar.
  useEffect(() => {
    if (!boot) return;
    const open = async () => {
      const m = /^#event=(.+)$/.exec(location.hash);
      if (!m) return;
      history.replaceState(null, '', location.pathname + location.search);
      setMobileTab('calendar');
      try {
        const id = decodeURIComponent(m[1]);
        const e = await api.getEvent(id);
        const today = parse(boot.now);
        const from = e.recurrence && parse(e.start) < today ? today : parse(e.start);
        const agenda = await api.agenda(dateKey(from), dateKey(addDays(from, e.recurrence ? 60 : 1)));
        const occ = agenda.occurrences.find((o) => o.eventId === id && parse(o.end) >= today)
          ?? agenda.occurrences.find((o) => o.eventId === id);
        if (occ) setSheet({ mode: 'edit', occurrence: occ });
        else toast('That event isn\'t on the calendar any more');
      } catch { toast('That event isn\'t on the calendar any more'); }
    };
    void open();
    window.addEventListener('hashchange', open);
    return () => window.removeEventListener('hashchange', open);
  }, [boot?.householdId]); // eslint-disable-line react-hooks/exhaustive-deps

  const { ctx, emitUi } = useAppContextValue({ boot, version, reloadBoot, toast, showAssistant, openSheet: setSheet, openSettings: setSettingsTab });

  useHouseholdChanges(boot?.householdId, boot?.version, {
    onStoreChanged: () => setVersion((v) => v + 1),
    onBootChanged: () => void reloadBoot(),
  });

  useEffect(() => uiBus.on((cmd) => {
    if (cmd.type === 'show_date' || cmd.type === 'highlight') { setGrid(false); setMobileTab('calendar'); }
    emitUi(cmd);
  }), [emitUi]);

  if (signedIn === 'out') {
    // Turning an invite down goes back to where they were: the app if already signed in, else plain sign-in.
    const decline = () => { setInvite(null); if (auth.session) setSignedIn('in'); };
    return <SignIn invite={invite} error={signInError} onSignedIn={() => setSignedIn('in')} onDecline={decline} />;
  }
  if (fatal) return <div className="fatal"><h1>Homebase</h1><p>{fatal}</p></div>;
  if (!boot || !ctx) return <div className="fatal"><p>Loading…</p></div>;

  const viewOnly = ctx.readOnly;
  const onboarding = !boot.settings.onboardingDone && !viewOnly;
  // Someone who can only look gets the calendar alone: the assistant changes things.
  const assistant = !viewOnly;

  // The calendar grid fills the screen, nothing else.
  if (grid && !onboarding) return (
    <AppContext.Provider value={ctx}>
      <div className="app grid-view">
        <main className="calendar-pane"><MonthView onAgenda={() => setGrid(false)} /></main>
        {sheet && <EventSheet request={sheet} onClose={() => setSheet(null)} />}
        {settingsTab && <SettingsDialog tab={settingsTab} onTab={setSettingsTab} onClose={() => setSettingsTab(null)} />}
        <Toasts toasts={toasts} />
      </div>
    </AppContext.Provider>
  );

  return (
    <AppContext.Provider value={ctx}>
      <div className={`app ${narrow ? 'narrow' : 'wide'}`}>
        {onboarding ? (
          <main className="calendar-pane"><Onboarding /></main>
        ) : (
          <main className="calendar-pane" hidden={narrow && assistant && mobileTab !== 'calendar'}>
            <Agenda narrow={narrow} onGrid={() => setGrid(true)} assistantCollapsed={assistantCollapsed || !assistant} onToggleAssistant={() => setAssistantCollapsed((c) => !c)} />
          </main>
        )}
        {assistant && !narrow && !assistantCollapsed && (
          <Splitter width={assistantWidth.width} onResize={assistantWidth.setWidth} onResizeEnd={assistantWidth.save} />
        )}
        {assistant && <aside
          className="assistant-pane"
          hidden={narrow ? mobileTab !== 'assistant' : assistantCollapsed}
          style={narrow ? undefined : { width: assistantWidth.width }}
        >
          <AssistantPane />
        </aside>}
        {assistant && narrow && (
          <nav className="tabbar">
            <button className={mobileTab === 'calendar' ? 'on' : ''} onClick={() => setMobileTab('calendar')}><CalendarDays aria-hidden /> Calendar</button>
            <button className={mobileTab === 'assistant' ? 'on' : ''} onClick={() => setMobileTab('assistant')}>
              <MessageCircle aria-hidden /> Assistant{boot.pending > 0 && <span className="badge">{boot.pending}</span>}
            </button>
          </nav>
        )}
        {sheet && <EventSheet request={sheet} onClose={() => setSheet(null)} />}
        {settingsTab && <SettingsDialog tab={settingsTab} onTab={setSettingsTab} onClose={() => setSettingsTab(null)} />}
        <Toasts toasts={toasts} />
      </div>
    </AppContext.Provider>
  );
}
