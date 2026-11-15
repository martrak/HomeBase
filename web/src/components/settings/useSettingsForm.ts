import { useState } from 'react';
import { api, type Settings } from '../../api';
import { useFlash } from '../../hooks/useFlash';
import { errorText, useApp } from '../../state';

/** Edit a copy of the household settings; save sends the whole object and keeps what the host returns. */
export function useSettingsForm() {
  const app = useApp();
  const [s, setS] = useState<Settings>(app.boot.settings);
  const [saved, flashSaved] = useFlash();
  const [error, setError] = useState<string | null>(null);
  const save = async (next: Settings) => {
    setError(null);
    try {
      setS(await api.saveSettings(next));
      flashSaved();
    } catch (e) { setError(errorText(e)); }
  };
  return { s, setS, save, saved, error };
}
