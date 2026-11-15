import { useEffect, useRef, useState } from 'react';
import { api } from '../api';
import { errorText, useApp } from '../state';

interface Attachment { file: File; url?: string }

const quick: { label: string; text: string }[] = [
  { label: "What's this week?", text: "What's on this week? Give me a short summary per person, and flag anything I need to sort out." },
  { label: 'Check childcare', text: 'Check the next two weeks for childcare problems: care gaps and ride gaps. Suggest fixes as proposals.' },
  { label: 'Find free time…', text: 'When are we all free this week for at least 90 minutes in the evening?' },
  { label: 'Important dates', text: 'What important dates are coming up in the next month? Anything I should prepare for?' },
];

/** Text, pasted or dropped images, phone photos; files are uploaded to imports/ and their paths sent with the prompt. */
export function Composer() {
  const app = useApp();
  const [text, setText] = useState('');
  const [files, setFiles] = useState<Attachment[]>([]);
  const [busy, setBusy] = useState(false);
  const [drag, setDrag] = useState(false);
  const picker = useRef<HTMLInputElement>(null);
  const camera = useRef<HTMLInputElement>(null);
  const box = useRef<HTMLTextAreaElement>(null);

  useEffect(() => () => files.forEach((f) => f.url && URL.revokeObjectURL(f.url)), []); // eslint-disable-line react-hooks/exhaustive-deps

  const add = (list: FileList | File[]) => {
    const next = Array.from(list).map((file) => ({ file, url: file.type.startsWith('image/') ? URL.createObjectURL(file) : undefined }));
    setFiles((f) => [...f, ...next]);
  };

  const send = async (override?: string) => {
    const prompt = (override ?? text).trim();
    if (!prompt && files.length === 0) return;
    setBusy(true);
    try {
      const uploaded = files.length ? await api.upload(files.map((f) => f.file)) : [];
      await api.prompt(prompt, uploaded.map((u) => u.path));
      if (!override) setText('');
      files.forEach((f) => f.url && URL.revokeObjectURL(f.url));
      setFiles([]);
    } catch (e) {
      app.toast(errorText(e), 'error');
    } finally {
      setBusy(false);
      box.current?.focus();
    }
  };

  return (
    <div
      className={`composer ${drag ? 'drag' : ''}`}
      onDragOver={(e) => { e.preventDefault(); setDrag(true); }}
      onDragLeave={() => setDrag(false)}
      onDrop={(e) => { e.preventDefault(); setDrag(false); if (e.dataTransfer.files.length) add(e.dataTransfer.files); }}
    >
      <div className="quick">
        {quick.map((q) => <button key={q.label} className="qbtn" disabled={busy} onClick={() => void send(q.text)}>{q.label}</button>)}
        <button className="qbtn" onClick={() => picker.current?.click()}>Import…</button>
      </div>
      {files.length > 0 && (
        <div className="attachments">
          {files.map((f, i) => (
            <span key={i} className="att">
              {f.url ? <img src={f.url} alt="" /> : <span className="file-ico">📄</span>}
              <span className="att-name">{f.file.name || 'photo'}</span>
              <button className="link" onClick={() => setFiles((all) => all.filter((_, j) => j !== i))} aria-label="Remove">✕</button>
            </span>
          ))}
        </div>
      )}
      <div className="compose-row">
        <button className="icon-btn" title="Take a photo (phone) or pick an image" onClick={() => camera.current?.click()}>📷</button>
        <textarea
          ref={box}
          rows={2}
          placeholder={files.length ? 'Add a hint, e.g. "only the no-school days" (optional)' : 'Ask about free time, add events, or paste a screenshot…'}
          value={text}
          onChange={(e) => setText(e.target.value)}
          onPaste={(e) => {
            const imgs = Array.from(e.clipboardData.files);
            if (imgs.length) { e.preventDefault(); add(imgs); }
          }}
          onKeyDown={(e) => {
            if (e.key === 'Enter' && !e.shiftKey && !e.nativeEvent.isComposing) { e.preventDefault(); void send(); }
          }}
        />
        <button className="btn primary" disabled={busy || (!text.trim() && files.length === 0)} onClick={() => void send()}>{busy ? '…' : 'Send'}</button>
      </div>
      <input ref={picker} type="file" hidden multiple accept="image/*,.pdf,.ics,.txt,.csv,.eml" onChange={(e) => { if (e.target.files) add(e.target.files); e.target.value = ''; }} />
      <input ref={camera} type="file" hidden accept="image/*" capture="environment" onChange={(e) => { if (e.target.files) add(e.target.files); e.target.value = ''; }} />
    </div>
  );
}
