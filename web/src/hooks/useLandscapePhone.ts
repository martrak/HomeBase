import { useEffect, useState } from 'react';

// A phone on its side: short and touch. Matched on height, not width, since big phones are over 860px wide this way.
const query = '(orientation: landscape) and (max-height: 520px) and (pointer: coarse)';

/** True while a phone is held in landscape, where the app shows the month calendar alone. */
export function useLandscapePhone(): boolean {
  const [on, setOn] = useState(() => window.matchMedia(query).matches);
  useEffect(() => {
    const mq = window.matchMedia(query);
    const change = () => setOn(mq.matches);
    mq.addEventListener('change', change);
    return () => mq.removeEventListener('change', change);
  }, []);
  return on;
}
