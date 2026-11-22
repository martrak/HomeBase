import { auth } from '../auth';

/**
 * Subscribing to a realtime channel: `/households/{id}` (something changed) or `/users/{id}/turns` (the
 * assistant's streamed turns). Locally the host serves channels as server-sent events at /api/realtime;
 * in the cloud this is where the AppSync Events WebSocket client goes, with the same channels and messages.
 * EventSource can't send headers, so the access token goes in the URL (the host doesn't log it). When the stream
 * is refused (the token ran out), it reconnects with a fresh token, backing off. The host also ends a stream when
 * the token that opened it runs out, sending `reauth` first: that reconnects at once, with a fresh token.
 */

export type RealtimeStatus = 'connecting' | 'open' | 'down';

export interface Subscription { close(): void }

export function subscribe(
  channel: string,
  onMessage: (type: string, data: unknown) => void,
  onStatus: (status: RealtimeStatus) => void,
  types: string[],
): Subscription {
  let es: EventSource | null = null;
  let closed = false;
  let retry: ReturnType<typeof setTimeout> | undefined;
  let delay = 1000;

  const open = async () => {
    if (closed) return;
    onStatus('connecting');
    const token = await auth.token();
    if (closed) return;
    if (!token) { onStatus('down'); return; }
    const source = new EventSource(`/api/realtime?channel=${encodeURIComponent(channel)}&access_token=${encodeURIComponent(token)}`);
    es = source;
    source.onopen = () => { delay = 1000; onStatus('open'); };
    source.onerror = () => {
      if (source.readyState !== EventSource.CLOSED) { onStatus('connecting'); return; } // reconnecting by itself
      // Refused (usually an expired token): reconnect with a fresh one, backing off.
      onStatus('down');
      retry = setTimeout(() => void open(), delay);
      delay = Math.min(delay * 2, 30_000);
    };
    source.addEventListener('reauth', () => {
      source.close();
      if (es === source) void open();
    });
    for (const type of types) {
      source.addEventListener(type, (ev) => {
        try { onMessage(type, JSON.parse((ev as MessageEvent).data)); } catch { /* a malformed message is only a missed signal */ }
      });
    }
  };
  void open();
  return { close: () => { closed = true; clearTimeout(retry); es?.close(); } };
}
