import { useCallback, useMemo, useRef, useState } from 'react';
import { api, type Bootstrap, type Occ, type Problem } from '../api';
import { apiChat } from '../assistant/apiChat';
import { auth } from '../auth';
import { errorText, type AppContextValue, type AskTarget, type SheetRequest, type UiCommand } from '../state';

/**
 * Builds what components get from useApp(). Holds the "ask about this event" state and the UI-command
 * listeners itself; `emitUi` passes a command from the host on to them.
 */
export function useAppContextValue(o: {
  boot: Bootstrap | null;
  version: number;
  reloadBoot: () => Promise<void>;
  toast: AppContextValue['toast'];
  showAssistant: () => void;
  openSheet: (req: SheetRequest | null) => void;
  openSettings: (tab: string) => void;
}): { ctx: AppContextValue | null; emitUi: (cmd: UiCommand) => void } {
  const { boot, version, reloadBoot, toast, showAssistant, openSheet, openSettings } = o;
  const [asking, setAsking] = useState<{ about: AskTarget; nonce: number } | null>(null);
  const listeners = useRef(new Set<(c: UiCommand) => void>());
  const emitUi = useCallback((cmd: UiCommand) => listeners.current.forEach((fn) => fn(cmd)), []);

  const ctx = useMemo<AppContextValue | null>(() => {
    if (!boot) return null;
    const byId = new Map(boot.members.map((m) => [m.id, m]));
    const readOnly = auth.session?.role === 'viewer';
    return {
      boot,
      readOnly,
      member: (id) => byId.get(id),
      version,
      reloadBoot,
      openSheet,
      toast,
      showAssistant,
      openSettings: (tab) => openSettings(readOnly ? 'account' : tab ?? 'household'),
      onUi: (fn) => {
        listeners.current.add(fn);
        return () => { listeners.current.delete(fn); };
      },
      asking,
      askAbout: (occ) => { openSheet(null); setAsking({ about: { kind: 'event', occ }, nonce: Date.now() }); showAssistant(); },
      askAboutDay: (date) => { openSheet(null); setAsking({ about: { kind: 'day', date }, nonce: Date.now() }); showAssistant(); },
      askAboutDate: (item) => { openSheet(null); setAsking({ about: { kind: 'date', item }, nonce: Date.now() }); showAssistant(); },
      askAboutHoliday: (name, date) => { openSheet(null); setAsking({ about: { kind: 'holiday', name, date }, nonce: Date.now() }); showAssistant(); },
      clearAsking: () => setAsking(null),
      askClaude: async (text) => {
        apiChat.send(text);
        showAssistant();
      },
      planCare: (p: Problem, caregiverId?: string) => openSheet({
        mode: 'new',
        draft: {
          title: caregiverId ? `${byId.get(caregiverId)?.name ?? 'Caregiver'} has the kids` : 'Childcare', kind: 'care',
          members: caregiverId ? [caregiverId, ...p.children] : [...p.children],
          start: p.start, end: p.end,
          notes: `Covers: ${p.message}`,
        },
      }),
    };
  }, [boot, version, reloadBoot, toast, showAssistant, asking, openSheet, openSettings]);

  return { ctx, emitUi };
}
