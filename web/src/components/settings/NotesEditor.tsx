import { useEffect, useState } from 'react';
import { api } from '../../api';
import { useFlash } from '../../hooks/useFlash';
import { errorText, useApp } from '../../state';

/** Household facts Claude reads at the start of every session. */
export function NotesEditor() {
  const app = useApp();
  const [text, setText] = useState<string | null>(null);
  const [saved, flashSaved] = useFlash();
  useEffect(() => { api.notes().then((n) => setText(n.text)).catch((e) => app.toast(errorText(e), 'error')); }, []); // eslint-disable-line react-hooks/exhaustive-deps
  if (text === null) return <p className="muted">Loading…</p>;
  return (
    <form className="card-form" onSubmit={(e) => { e.preventDefault(); api.saveNotes(text).then(flashSaved).catch((er) => app.toast(errorText(er), 'error')); }}>
      <p className="muted small">Household facts Claude reads at the start of every session ("soccer is always at the north field", "Grandma can't drive after dark"). Claude can suggest additions; you review them.</p>
      <textarea rows={14} value={text} onChange={(e) => setText(e.target.value)} />
      <div className="row"><button className="btn primary">Save notes</button>{saved && <span className="ok-line">Saved</span>}</div>
    </form>
  );
}
