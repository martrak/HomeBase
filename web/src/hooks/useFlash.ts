import { useCallback, useState } from 'react';

/** A flag that turns itself off again, e.g. for a brief "Saved". */
export function useFlash(ms = 1500): [boolean, () => void] {
  const [on, setOn] = useState(false);
  const flash = useCallback(() => {
    setOn(true);
    window.setTimeout(() => setOn(false), ms);
  }, [ms]);
  return [on, flash];
}
