/**
 * Subscribing to a realtime channel: `/households/{id}` (something changed) or `/users/{id}/turns` (the
 * assistant's streamed turns). Locally the host serves channels as server-sent events at /api/realtime;
 * in the cloud this is where the AppSync Events WebSocket client goes, with the same channels and messages.
 */

export type RealtimeStatus = 'connecting' | 'open' | 'down';

export interface Subscription { close(): void }

export function subscribe(
  channel: string,
  onMessage: (type: string, data: unknown) => void,
  onStatus: (status: RealtimeStatus) => void,
  types: string[],
): Subscription {
  onStatus('connecting');
  const es = new EventSource(`/api/realtime?channel=${encodeURIComponent(channel)}`);
  es.onopen = () => onStatus('open');
  // EventSource reconnects by itself; report the gap so callers can poll meanwhile.
  es.onerror = () => onStatus(es.readyState === EventSource.CLOSED ? 'down' : 'connecting');
  for (const type of types) {
    es.addEventListener(type, (ev) => {
      try { onMessage(type, JSON.parse((ev as MessageEvent).data)); } catch { /* a malformed message is only a missed signal */ }
    });
  }
  return { close: () => es.close() };
}
