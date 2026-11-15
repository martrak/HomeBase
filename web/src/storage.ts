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
