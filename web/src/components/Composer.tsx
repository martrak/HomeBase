import { useEffect, useRef, useState } from 'react';
import { api, type Occ } from '../api';
import { errorText, useApp } from '../state';
import { dayLabel, parse, range } from '../time';
import { getApiKey } from '../assistant/apiKey';
import { apiChat } from '../assistant/apiChat';
import './Composer.css';

interface Attachment { file: File; url?: string }

const quick: { label: string; text: string }[] = [
  { label: "What's this week?", text: "What's on this week? Give me a short summary per person, and flag anything I need to sort out." },
  { label: 'Check childcare', text: 'Check the next two weeks for childcare problems: care gaps and ride gaps. Suggest fixes as proposals.' },
  { label: 'Find free time…', text: 'When are we all free this week for at least 90 minutes in the evening?' },
  { label: 'Important dates', text: 'What important dates are coming up in the next month? Anything I should prepare for?' },
];

/** Starters for a prompt about one event: they fill the box so the person can finish the sentence. */
const eventStarters: { label: string; text: string }[] = [
  { label: 'Move it…', text: 'Move this to ' },
  { label: 'Just this once…', text: 'Only this time: ' },
  { label: 'Who can drive?', text: 'Who can drive for this one? Suggest a driver for drop-off and pick-up.' },
  { label: 'Cover the kids?', text: 'Are the kids covered while this is on? If not, propose a care plan.' },
  { label: 'Cancel it', text: 'Cancel just this one.' },
  { label: 'Add a note…', text: 'Add a note: ' },
];

function aboutLine(o: Occ, name: (id: string) => string): string {
  const when = `${dayLabel(parse(o.start))} ${o.allDay ? range(o.start, o.end, true) : range(o.start, o.end)}`;
  return `[About the event "${o.title}" · ${when} · ${o.members.map(name).join(', ')}${o.locationName ? ` · at ${o.locationName}` : ''}`
    + `${o.recurring ? ' · repeating' : ''} · occurrence_id ${o.id}]`;
}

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
  const [about, setAbout] = useState<Occ | null>(null);

  // "Ask" on an event: show which event this is about and put the cursor in the box.
  useEffect(() => {
    if (!app.asking) return;
    setAbout(app.asking.occ);
    app.clearAsking();
    window.setTimeout(() => box.current?.focus(), 50);
  }, [app.asking?.nonce]); // eslint-disable-line react-hooks/exhaustive-deps

  const start = (t: string) => {
    setText(t);
    window.setTimeout(() => {
      const el = box.current;
      if (el) { el.focus(); el.setSelectionRange(t.length, t.length); }
    }, 0);
  };

  useEffect(() => () => files.forEach((f) => f.url && URL.revokeObjectURL(f.url)), []); // eslint-disable-line react-hooks/exhaustive-deps

  const add = (list: FileList | File[]) => {
    const next = Array.from(list).map((file) => ({ file, url: file.type.startsWith('image/') ? URL.createObjectURL(file) : undefined }));
    setFiles((f) => [...f, ...next]);
  };

  const send = async (override?: string) => {
    const typed = (override ?? text).trim();
    if (!typed && files.length === 0) return;
    const prompt = about && !override ? `${aboutLine(about, (id) => app.member(id)?.name ?? id)}\n${typed}` : typed;
    setBusy(true);
    try {
      const uploaded = files.length ? await api.upload(files.map((f) => f.file)) : [];
      if (getApiKey()) apiChat.send(prompt, uploaded.map((u, i) => ({ file: files[i].file, path: u.path })));
      else await api.prompt(prompt, uploaded.map((u) => u.path));
      if (!override) { setText(''); setAbout(null); }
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
      {about ? (
        <>
          <div className="about-chip">
            <span className="about-label">About</span>
            <b>{about.title}</b>
            <span className="muted">{dayLabel(parse(about.start))} {about.allDay ? range(about.start, about.end, true) : range(about.start, about.end)}</span>
            <button className="link" onClick={() => setAbout(null)} aria-label="Not about this event">✕</button>
          </div>
          <div className="quick">
            {eventStarters.map((q) => <button key={q.label} className="qbtn" disabled={busy} onClick={() => start(q.text)}>{q.label}</button>)}
          </div>
        </>
      ) : (
        <div className="quick">
          {quick.map((q) => <button key={q.label} className="qbtn" disabled={busy} onClick={() => void send(q.text)}>{q.label}</button>)}
          <button className="qbtn" onClick={() => picker.current?.click()}>Import…</button>
        </div>
      )}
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
          placeholder={about ? `What about ${about.title}? e.g. "move it to 4pm" or "Kristen drives"` : files.length ? 'Add a hint, e.g. "only the no-school days" (optional)' : 'Ask about free time, add events, or paste a screenshot…'}
          value={text}
          onChange={(e) => setText(e.target.value)}
          onPaste={(e) => {
            const imgs = Array.from(e.clipboardData.files);
            if (imgs.length) { e.preventDefault(); add(imgs); }
          }}
          onKeyDown={(e) => {
            if (e.key === 'Enter' && !e.shiftKey && !e.nativeEvent.isComposing) { e.preventDefault(); void send(); }
            if (e.key === 'Escape' && about && !text) setAbout(null);
          }}
        />
        <button className="btn primary" disabled={busy || (!text.trim() && files.length === 0)} onClick={() => void send()}>{busy ? '…' : 'Send'}</button>
      </div>
      <input ref={picker} type="file" hidden multiple accept="image/*,.pdf,.ics,.txt,.csv,.eml" onChange={(e) => { if (e.target.files) add(e.target.files); e.target.value = ''; }} />
      <input ref={camera} type="file" hidden accept="image/*" capture="environment" onChange={(e) => { if (e.target.files) add(e.target.files); e.target.value = ''; }} />
    </div>
  );
}
