import { auth, type AuthConfig } from '../auth';

/**
 * Subscribing to a realtime channel: `/households/{id}` (something changed) or `/users/{id}/turns` (the
 * assistant's streamed turns). Locally the host serves channels as server-sent events at /api/realtime; in the
 * cloud they're AppSync Events channels, with the same names and messages. Which one comes from /api/auth/config.
 */

export type RealtimeStatus = 'connecting' | 'open' | 'down';

export interface Subscription { close(): void }

type RealtimeConfig = NonNullable<AuthConfig['realtime']>;
let config: Promise<RealtimeConfig> | null = null;

function realtimeConfig(): Promise<RealtimeConfig> {
  config ??= auth.config()
    .then((c) => c.realtime ?? ({ kind: 'local' } as const))
    .catch((e) => { config = null; throw e; }); // offline: ask again next time
  return config;
}

export function subscribe(
  channel: string,
  onMessage: (type: string, data: unknown) => void,
  onStatus: (status: RealtimeStatus) => void,
  types: string[],
): Subscription {
  let inner: Subscription | null = null;
  let closed = false;
  let retry: ReturnType<typeof setTimeout> | undefined;
  const start = () => {
    onStatus('connecting');
    realtimeConfig().then((c) => {
      if (closed) return;
      inner = c.kind === 'appsync'
        ? subscribeAppSync(c, channel, onMessage, onStatus, types)
        : subscribeLocal(channel, onMessage, onStatus, types);
    }, () => {
      if (closed) return;
      onStatus('down');
      retry = setTimeout(start, 5000);
    });
  };
  start();
  return { close: () => { closed = true; clearTimeout(retry); inner?.close(); } };
}

/** When a JWT runs out (its `exp`, in ms), or null if it can't be read. */
function expiresAt(token: string): number | null {
  try {
    const payload = JSON.parse(atob(token.split('.')[1].replace(/-/g, '+').replace(/_/g, '/')));
    return typeof payload.exp === 'number' ? payload.exp * 1000 : null;
  } catch {
    return null;
  }
}

const base64Url = (s: string) => btoa(s).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');

/**
 * One AppSync Events WebSocket per channel. The access token goes in the `header-` subprotocol (connecting) and in
 * the subscribe message; the realtime authorizer checks it, the channel and the membership. A subscription outlives
 * the token that opened it, so this reconnects just before the token runs out, as the local stream does with
 * `reauth`: someone removed from the household stops hearing it within one token lifetime. Each event is
 * `{ type, data }`.
 */
function subscribeAppSync(
  cfg: { httpDomain: string; realtimeDomain: string },
  channel: string,
  onMessage: (type: string, data: unknown) => void,
  onStatus: (status: RealtimeStatus) => void,
  types: string[],
): Subscription {
  let ws: WebSocket | null = null;
  let subscriptionId = '';
  let closed = false;
  let retry: ReturnType<typeof setTimeout> | undefined;
  let renew: ReturnType<typeof setTimeout> | undefined;
  let watchdog: ReturnType<typeof setTimeout> | undefined;
  let delay = 1000;
  const wanted = new Set(types);

  const clearTimers = () => { clearTimeout(retry); clearTimeout(renew); clearTimeout(watchdog); };

  const reconnect = (after: number) => {
    clearTimers();
    const old = ws;
    ws = null;
    try { old?.close(); } catch { /* already closed */ }
    if (!closed) retry = setTimeout(() => void open(), after);
  };

  const backOff = () => {
    onStatus('down');
    reconnect(delay);
    delay = Math.min(delay * 2, 30_000);
  };

  const open = async () => {
    if (closed) return;
    onStatus('connecting');
    const token = await auth.token();
    if (closed) return;
    if (!token) { onStatus('down'); return; }
    const authorization = { host: cfg.httpDomain, Authorization: token };
    const socket = new WebSocket(`wss://${cfg.realtimeDomain}/event/realtime`,
      ['aws-appsync-event-ws', `header-${base64Url(JSON.stringify(authorization))}`]);
    ws = socket;
    subscriptionId = crypto.randomUUID();
    let timeoutMs = 300_000;
    // No keep-alive within the timeout AppSync gave: the connection is dead even if the socket hasn't noticed.
    const alive = () => {
      clearTimeout(watchdog);
      watchdog = setTimeout(() => { if (ws === socket) backOff(); }, timeoutMs);
    };

    socket.onopen = () => socket.send(JSON.stringify({ type: 'connection_init' }));
    socket.onmessage = (ev) => {
      let msg: { type?: string; event?: unknown; connectionTimeoutMs?: number };
      try { msg = JSON.parse(String(ev.data)); } catch { return; }
      switch (msg.type) {
        case 'connection_ack':
          if (typeof msg.connectionTimeoutMs === 'number') timeoutMs = msg.connectionTimeoutMs;
          alive();
          socket.send(JSON.stringify({ type: 'subscribe', id: subscriptionId, channel, authorization }));
          break;
        case 'ka':
          alive();
          break;
        case 'subscribe_success': {
          delay = 1000;
          onStatus('open');
          const exp = expiresAt(token);
          // auth.token() hands out a fresh token once this one is close to running out.
          if (exp) renew = setTimeout(() => { if (ws === socket) reconnect(0); }, Math.max(5_000, exp - Date.now() - 30_000));
          break;
        }
        case 'subscribe_error':
          backOff();
          break;
        case 'data': {
          const events = Array.isArray(msg.event) ? msg.event : [msg.event];
          for (const e of events) {
            try {
              const parsed = (typeof e === 'string' ? JSON.parse(e) : e) as { type?: string; data?: unknown } | null;
              if (parsed?.type && wanted.has(parsed.type)) onMessage(parsed.type, parsed.data);
            } catch { /* a malformed message is only a missed signal */ }
          }
          break;
        }
      }
    };
    socket.onclose = () => { if (ws === socket && !closed) backOff(); };
  };

  void open();
  return {
    close: () => {
      closed = true;
      clearTimers();
      const socket = ws;
      ws = null;
      if (socket?.readyState === WebSocket.OPEN) {
        try { socket.send(JSON.stringify({ type: 'unsubscribe', id: subscriptionId })); } catch { /* closing anyway */ }
      }
      socket?.close();
    },
  };
}

/**
 * The local stand-in: server-sent events from the host at /api/realtime. EventSource can't send headers, so the
 * access token goes in the URL (the host doesn't log it). When the stream is refused (the token ran out), it
 * reconnects with a fresh token, backing off. The host also ends a stream when the token that opened it runs out,
 * sending `reauth` first: that reconnects at once, with a fresh token.
 */
function subscribeLocal(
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
