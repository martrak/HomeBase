import { useSyncExternalStore } from 'react';
import { readStored, writeStored } from '../storage';

/**
 * TESTING ONLY: an Anthropic API key kept in this browser's localStorage. When one is set, the assistant
 * pane talks to the Claude API directly from the browser instead of the Claude Code session on the host.
 * Anyone with access to this browser profile can read the key, so use a temporary key.
 */
const KEY = 'hb.anthropicApiKey';
const listeners = new Set<() => void>();

export function getApiKey(): string | null {
  const v = readStored(KEY)?.trim();
  return v ? v : null;
}

export function setApiKey(value: string | null): void {
  if (value?.trim()) writeStored(KEY, value.trim());
  else {
    try { localStorage.removeItem(KEY); } catch { /* nothing stored */ }
  }
  listeners.forEach((fn) => fn());
}

function subscribe(fn: () => void): () => void {
  listeners.add(fn);
  const onStorage = (e: StorageEvent) => { if (e.key === KEY) fn(); };
  window.addEventListener('storage', onStorage);
  return () => { listeners.delete(fn); window.removeEventListener('storage', onStorage); };
}

/** The stored key (or null), updating when it changes in this tab or another. */
export function useApiKey(): string | null {
  return useSyncExternalStore(subscribe, getApiKey, () => null);
}
