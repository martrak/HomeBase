import { useEffect, useRef } from 'react';
import type { AssistantState } from '../api';
import type { UiCommand } from '../state';

interface Handlers {
  /** Something in the store changed: views should refetch. Debounced. */
  onStoreChanged: () => void;
  /** Members, places, settings or proposals changed: bootstrap data should reload. Debounced. */
  onBootChanged: () => void;
  /** A command from Claude's UI tools. */
  onUi: (cmd: UiCommand) => void;
  onAssistant: (state: AssistantState) => void;
}

const bootEntities = ['member', 'place', 'settings', 'proposal'];

/** Subscribes to the host's server-sent event stream for the life of the app. */
export function useLiveUpdates(handlers: Handlers): void {
  const latest = useRef(handlers);
  useEffect(() => { latest.current = handlers; });

  useEffect(() => {
    let timer: number | undefined;
    let bootTimer: number | undefined;
    const es = new EventSource('/api/stream');
    es.addEventListener('changed', (ev) => {
      const { entity } = JSON.parse((ev as MessageEvent).data) as { entity: string };
      window.clearTimeout(timer);
      timer = window.setTimeout(() => latest.current.onStoreChanged(), 120);
      if (bootEntities.includes(entity)) {
        window.clearTimeout(bootTimer);
        bootTimer = window.setTimeout(() => latest.current.onBootChanged(), 150);
      }
    });
    es.addEventListener('ui', (ev) => latest.current.onUi(JSON.parse((ev as MessageEvent).data) as UiCommand));
    es.addEventListener('assistant', (ev) => latest.current.onAssistant(JSON.parse((ev as MessageEvent).data) as AssistantState));
    return () => { es.close(); window.clearTimeout(timer); window.clearTimeout(bootTimer); };
  }, []);
}
