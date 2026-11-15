import { useCallback, useState } from 'react';
import { readStored, writeStored } from '../storage';

/** A boolean remembered on this device. */
export function useStoredFlag(key: string): [boolean, (value: boolean) => void] {
  const [value, setValue] = useState(() => readStored(key) === '1');
  const set = useCallback((next: boolean) => {
    setValue(next);
    writeStored(key, next ? '1' : '0');
  }, [key]);
  return [value, set];
}
