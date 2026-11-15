import { useEffect, useRef } from 'react';
import { Terminal as XTerm } from '@xterm/xterm';
import { FitAddon } from '@xterm/addon-fit';
import './Terminal.css';

/** The shared Claude session, streamed over /ws/assistant. Reconnects if the socket drops. */
export function Terminal() {
  const host = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (!host.current) return;
    const dark = window.matchMedia('(prefers-color-scheme: dark)').matches;
    const term = new XTerm({
      fontFamily: 'Cascadia Mono, Consolas, Menlo, monospace',
      fontSize: window.innerWidth < 600 ? 11 : 13,
      cursorBlink: true,
      convertEol: false,
      scrollback: 5000,
      theme: dark
        ? { background: '#1b1d22', foreground: '#e6e6e6' }
        : { background: '#fbfaf7', foreground: '#1f2328', cursor: '#4f7cac', selectionBackground: '#cfdcec' },
    });
    const fit = new FitAddon();
    term.loadAddon(fit);
    term.open(host.current);

    let ws: WebSocket | null = null;
    let closed = false;
    let retry: number | undefined;

    const sendSize = () => {
      try { fit.fit(); } catch { /* not visible */ }
      if (ws?.readyState === WebSocket.OPEN && term.cols > 0) ws.send(JSON.stringify({ type: 'resize', cols: term.cols, rows: term.rows }));
    };

    const connect = () => {
      const proto = location.protocol === 'https:' ? 'wss' : 'ws';
      ws = new WebSocket(`${proto}://${location.host}/ws/assistant`);
      ws.binaryType = 'arraybuffer';
      ws.onopen = () => { term.reset(); sendSize(); };
      ws.onmessage = (ev) => {
        if (ev.data instanceof ArrayBuffer) term.write(new Uint8Array(ev.data));
        else term.write(String(ev.data));
      };
      ws.onclose = () => {
        if (closed) return;
        retry = window.setTimeout(connect, 2000);
      };
    };
    connect();

    const input = term.onData((text) => {
      if (ws?.readyState === WebSocket.OPEN) ws.send(JSON.stringify({ type: 'input', text }));
    });
    const ro = new ResizeObserver(() => sendSize());
    ro.observe(host.current);

    return () => {
      closed = true;
      window.clearTimeout(retry);
      ro.disconnect();
      input.dispose();
      ws?.close();
      term.dispose();
    };
  }, []);

  return <div className="terminal" ref={host} />;
}
