import { useEffect, useRef } from 'react';
import { api } from '../api';
import { subscribe, type RealtimeStatus } from '../realtime';

interface Handlers {
  /** Something in the store changed: views should refetch. Debounced. */
  onStoreChanged: () => void;
  /** Members, places, settings or proposals changed: bootstrap data should reload. Debounced. */
  onBootChanged: () => void;
}

const bootEntities = ['member', 'place', 'settings', 'proposal', 'import'];
const SAFETY_POLL_MS = 5 * 60_000;
const DOWN_POLL_MS = 20_000;

/**
 * Keeps the app in step with other devices' (and the assistant's) changes. A pushed `{ version, entities }`
 * on the household's channel is only a signal; `/api/sync?since=` is the one way changes are read, so a
 * missed message only delays an update. Catches up straight away when the app becomes visible, regains
 * focus, comes back online or (re)connects; polls every 5 minutes as a safety net, and every 20 seconds
 * while the connection is down. The connection is closed while the app is hidden.
 */
export function useHouseholdChanges(householdId: number | undefined, initialVersion: number | undefined, handlers: Handlers): void {
  const latest = useRef(handlers);
  useEffect(() => { latest.current = handlers; });

  useEffect(() => {
    if (householdId === undefined || initialVersion === undefined) return;
    let version = initialVersion;
    let status: RealtimeStatus = 'connecting';
    let sub: { close(): void } | null = null;
    let storeTimer: number | undefined;
    let bootTimer: number | undefined;
    let pollTimer: number | undefined;
    let syncing = false;
    let disposed = false;

    const apply = (entities: string[], all: boolean) => {
      if (all || entities.length > 0) {
        window.clearTimeout(storeTimer);
        storeTimer = window.setTimeout(() => latest.current.onStoreChanged(), 120);
      }
      if (all || entities.some((e) => bootEntities.includes(e))) {
        window.clearTimeout(bootTimer);
        bootTimer = window.setTimeout(() => latest.current.onBootChanged(), 150);
      }
    };

    const sync = async () => {
      if (syncing || disposed) return;
      syncing = true;
      try {
        const r = await api.sync(version);
        if (r.version > version) { version = r.version; apply(r.entities, r.all); }
      } catch { /* offline or signed out: the next trigger tries again */ } finally { syncing = false; }
    };

    const schedulePoll = () => {
      window.clearTimeout(pollTimer);
      if (document.visibilityState !== 'visible') return;
      pollTimer = window.setTimeout(() => { void sync(); schedulePoll(); }, status === 'open' ? SAFETY_POLL_MS : DOWN_POLL_MS);
    };

    const connect = () => {
      if (sub) return;
      sub = subscribe(`/households/${householdId}`, (_type, data) => {
        const msg = data as { version?: number; entities?: string[] };
        if (typeof msg.version === 'number' && msg.version > version) void sync();
      }, (s) => {
        const was = status;
        status = s;
        if (s === 'open' && was !== 'open') void sync(); // catch up on anything missed while connecting
        if (s !== was) schedulePoll();
      }, ['changed']);
    };

    const disconnect = () => { sub?.close(); sub = null; status = 'down'; };

    const onVisible = () => {
      if (document.visibilityState === 'visible') { connect(); void sync(); schedulePoll(); }
      else { disconnect(); window.clearTimeout(pollTimer); }
    };
    const onWake = () => { void sync(); };

    document.addEventListener('visibilitychange', onVisible);
    window.addEventListener('focus', onWake);
    window.addEventListener('online', onWake);
    if (document.visibilityState === 'visible') { connect(); schedulePoll(); }

    return () => {
      disposed = true;
      document.removeEventListener('visibilitychange', onVisible);
      window.removeEventListener('focus', onWake);
      window.removeEventListener('online', onWake);
      disconnect();
      window.clearTimeout(storeTimer); window.clearTimeout(bootTimer); window.clearTimeout(pollTimer);
    };
    // initialVersion only seeds the first subscription; later bootstraps must not restart it.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [householdId]);
}
