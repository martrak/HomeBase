import type { ReactNode } from 'react';
import './SlideAway.css';

/**
 * Keeps its content rendered and slides it shut (height to nothing, fading) when `hidden`, and open again after,
 * instead of popping it in and out. Used for the rows that make way while the phone keyboard is open.
 */
export function SlideAway({ hidden, children }: { hidden: boolean; children: ReactNode }) {
  return (
    <div className={`slide-away ${hidden ? 'shut' : ''}`} aria-hidden={hidden || undefined} inert={hidden || undefined}>
      <div className="slide-away-inner">{children}</div>
    </div>
  );
}
