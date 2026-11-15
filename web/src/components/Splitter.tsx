import { useState } from 'react';
import { readStored, writeStored } from '../storage';

/** A pane width remembered on this device. */
export function useStoredWidth(key: string, fallback: number) {
  const [width, setWidth] = useState(() => {
    const v = Number(readStored(key));
    return v > 0 ? v : fallback;
  });
  const save = (w: number) => writeStored(key, String(w));
  return { width, setWidth, save };
}

/**
 * A vertical drag handle on the left edge of a right-hand pane: dragging left widens the pane.
 * The pane stays at least `min` wide and leaves the rest of the window at least `keep` wide.
 */
export function Splitter({ width, onResize, onResizeEnd, min = 320, keep = 360 }: {
  width: number;
  onResize: (w: number) => void;
  onResizeEnd: (w: number) => void;
  min?: number;
  keep?: number;
}) {
  const start = (e: React.PointerEvent) => {
    e.preventDefault();
    const startX = e.clientX;
    let w = width;
    const move = (ev: PointerEvent) => {
      w = Math.min(Math.max(width - (ev.clientX - startX), min), window.innerWidth - keep);
      onResize(w);
    };
    const up = () => {
      window.removeEventListener('pointermove', move);
      window.removeEventListener('pointerup', up);
      onResizeEnd(w);
    };
    window.addEventListener('pointermove', move);
    window.addEventListener('pointerup', up);
  };
  return <div className="splitter" onPointerDown={start} role="separator" aria-orientation="vertical" />;
}
