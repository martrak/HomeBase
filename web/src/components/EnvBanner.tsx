import { useEffect, useState } from 'react';
import { auth } from '../auth';
import './EnvBanner.css';

/** A strip across the top naming which copy of the app this is ("Dev", "Personal"), from the server. None for the real thing. */
export function EnvBanner() {
  const [label, setLabel] = useState<string | null>(null);

  useEffect(() => {
    void auth.config().then((c) => setLabel(c.environment ?? null)).catch(() => {});
  }, []);

  useEffect(() => {
    if (!label) return;
    const root = document.documentElement;
    root.style.setProperty('--env-banner', '22px');
    const title = document.title;
    document.title = `${label} · ${title}`;
    return () => { root.style.removeProperty('--env-banner'); document.title = title; };
  }, [label]);

  if (!label) return null;
  return (
    <div className={`env-banner ${label.toLowerCase()}`} role="note">
      {label}<span className="host">{location.host}</span>
    </div>
  );
}
