/**
 * Per-device conveniences in localStorage. It can be missing or throw (private windows, blocked site data),
 * so these never throw: reads fall back to null and writes are dropped.
 */
export function readStored(key: string): string | null {
  try { return localStorage.getItem(key); } catch { return null; }
}

export function writeStored(key: string, value: string): void {
  try { localStorage.setItem(key, value); } catch { /* per-device convenience only */ }
}

/** What this device opens on: the agenda, the calendar grid or the assistant. */
export type StartPage = 'agenda' | 'grid' | 'assistant';
const START_PAGE = 'hb.startPage';
// Before the choice had three options it was a checkbox for the assistant.
const START_ON_ASSISTANT = 'hb.startOnAssistant';

export function readStartPage(): StartPage {
  const v = readStored(START_PAGE);
  if (v === 'agenda' || v === 'grid' || v === 'assistant') return v;
  return readStored(START_ON_ASSISTANT) === '1' ? 'assistant' : 'agenda';
}

export const writeStartPage = (v: StartPage) => writeStored(START_PAGE, v);
