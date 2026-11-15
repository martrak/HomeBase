import { useEffect, useRef, useState } from 'react';
import QRCode from 'qrcode';
import { api } from '../../api';
import './ConnectPhone.css';

/** A QR code to sign a phone in, or how to set up Tailscale first. */
export function ConnectPhone({ onSettings }: { onSettings: () => void }) {
  const [info, setInfo] = useState<{ local: string; phone?: string | null; hint: string } | null>(null);
  const canvas = useRef<HTMLCanvasElement>(null);
  useEffect(() => { api.pairing().then(setInfo).catch(() => {}); }, []);
  useEffect(() => {
    if (info?.phone && canvas.current) void QRCode.toCanvas(canvas.current, info.phone, { width: 220, margin: 1 });
  }, [info]);
  if (!info) return <p className="muted">Loading…</p>;
  return (
    <div className="card-form">
      {info.phone ? (
        <>
          <p>Scan this with your phone's camera to sign in. It works from anywhere on your tailnet.</p>
          <canvas ref={canvas} className="qr" />
          <p className="muted small break">{info.phone}</p>
          <p className="muted small">Add it to your home screen for an app-like icon. Keep this code private: anyone with it can see and change the calendar.</p>
        </>
      ) : (
        <>
          <p>To use Homebase on a phone, the PC needs to be reachable over HTTPS on your own devices only:</p>
          <ol>
            <li>Install Tailscale on this PC and on the phone, signed in to the same account.</li>
            <li>On this PC run: <code>{info.hint.match(/'(.+?)'/)?.[1] ?? 'tailscale serve --bg 5280'}</code></li>
            <li>Copy the <code>https://….ts.net</code> address it prints into <button className="link" onClick={onSettings}>Household settings</button>, then come back here for the QR code.</li>
          </ol>
        </>
      )}
    </div>
  );
}
