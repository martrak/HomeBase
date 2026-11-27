import { Camera, ClipboardPaste, FileText, Paperclip, Plus, X } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import { api, type ImportantDate, type Occ } from '../api';
import { errorText, useApp, type AskTarget } from '../state';
import { dayLabel, longDayLabel, parse, range, relativeDays } from '../time';
import { apiChat, type ChatFile } from '../assistant/apiChat';
import { draftBus } from '../assistant/draftBus';
import { messageProblem, prepare, type Prepared } from '../imports/prepare';
import { useKeyboardOpen } from '../hooks/useKeyboardOpen';
import { SlideAway } from './SlideAway';
import './Composer.css';

/** An attached file: prepared (shrunk, converted, checked) as soon as it's added, uploaded on Send. */
interface Attachment { key: number; file: File; url?: string; prepared?: Prepared }

let nextKey = 1;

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

/** Starters for a prompt about one day. */
const dayStarters: { label: string; text: string }[] = [
  { label: "What's on?", text: "What's on this day? Flag anything I need to sort out." },
  { label: 'Kids covered?', text: 'Are the kids covered all day, including rides? If not, propose fixes.' },
  { label: 'Free time?', text: 'When is everyone free this day?' },
  { label: 'Add…', text: 'Add ' },
  { label: 'Day off…', text: 'Make this a day off for ' },
];

/** Starters for a prompt about an important date coming up (a birthday, a flagged event). */
const dateStarters: { label: string; text: string }[] = [
  { label: 'Anything to prepare?', text: 'What do I need to sort out before this, and by when?' },
  { label: 'Plan something…', text: 'Help me plan ' },
  { label: 'Free time around it?', text: 'When is everyone free in the days around this?' },
  { label: 'Remind me…', text: 'Remind me about this ' },
];

/** Starters for a prompt about a public holiday coming up that isn't set up yet. */
const holidayStarters: { label: string; text: string }[] = [
  { label: "Who's off?", text: 'Set this up as a day off for ' },
  { label: 'Kids off school?', text: 'Are the kids off school for this? If so, set it up and check who covers them.' },
  { label: 'Childcare?', text: 'If the kids are off this day, who covers them? Propose a plan.' },
  { label: 'Everyone off', text: "We're all off for this one: set it up." },
];

const dayDate = (date: string) => parse(`${date}T00:00:00`);

/** Reading the clipboard on a button press (Safari shows its own "Paste" bubble to confirm). */
const canReadClipboard = typeof navigator !== 'undefined' && !!navigator.clipboard?.read;

/** Pasted files (screenshots, copied photos or documents); some browsers only expose them as items. */
function pastedFiles(data: DataTransfer): File[] {
  const files = Array.from(data.files);
  if (files.length) return files;
  return Array.from(data.items).filter((i) => i.kind === 'file').map((i) => i.getAsFile()).filter((f): f is File => !!f);
}

/** A clipboard image as a named file, so it reads "Pasted image.png" in the attachments. */
function namedPaste(blob: Blob, n: number): File {
  const ext = blob.type.split('/')[1]?.replace('jpeg', 'jpg') ?? 'png';
  return new File([blob], `Pasted image${n ? ` ${n + 1}` : ''}.${ext}`, { type: blob.type });
}

/** "What about …?" target name for the chip label and placeholder. */
function aboutName(a: AskTarget): string {
  if (a.kind === 'event') return a.occ.title;
  if (a.kind === 'date') return a.item.title;
  if (a.kind === 'holiday') return a.name;
  return longDayLabel(dayDate(a.date));
}

function aboutLine(a: AskTarget, name: (id: string) => string): string {
  if (a.kind === 'day') return `[About ${longDayLabel(dayDate(a.date))} · date ${a.date}]`;
  if (a.kind === 'holiday') return `[About the holiday "${a.name}" · ${longDayLabel(dayDate(a.date))} · date ${a.date} · not set up yet: nobody is marked off]`;
  if (a.kind === 'date') {
    const d = a.item, day = d.date.slice(0, 10);
    const what = d.kind === 'birthday' ? d.title : `the important event "${d.title}"`;
    return `[About ${what}, coming up ${relativeDays(d.daysAway)} · ${longDayLabel(dayDate(day))} · date ${day}`
      + `${d.members.length ? ` · ${d.members.map(name).join(', ')}` : ''}${d.occurrenceId ? ` · occurrence_id ${d.occurrenceId}` : ''}]`;
  }
  const o = a.occ;
  const when = `${dayLabel(parse(o.start))} ${o.allDay ? range(o.start, o.end, true) : range(o.start, o.end)}`;
  return `[About the event "${o.title}" · ${when} · ${o.members.map(name).join(', ')}${o.locationName ? ` · at ${o.locationName}` : ''}`
    + `${o.recurring ? ' · repeating' : ''} · occurrence_id ${o.id}]`;
}

/**
 * Text, pasted or dropped images, phone photos and documents. Files are checked against the attachment limits
 * when added, uploaded on Send, and passed to the assistant with their source_ref ("import:<id>").
 */
export function Composer() {
  const app = useApp();
  const [text, setText] = useState('');
  const [files, setFiles] = useState<Attachment[]>([]);
  const [busy, setBusy] = useState(false);
  const [drag, setDrag] = useState(false);
  const picker = useRef<HTMLInputElement>(null);
  const camera = useRef<HTMLInputElement>(null);
  const box = useRef<HTMLTextAreaElement>(null);
  const [addMenu, setAddMenu] = useState(false);
  const addWrap = useRef<HTMLDivElement>(null);
  const [about, setAbout] = useState<AskTarget | null>(null);
  // While typing on a phone, the suggestions only take room from the conversation.
  const keyboard = useKeyboardOpen();

  // "Ask" on an event or a day: show what this is about and put the cursor in the box.
  useEffect(() => {
    if (!app.asking) return;
    setAbout(app.asking.about);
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

  // A card's "It ends at…" prompt: in the box, for the person to finish.
  useEffect(() => draftBus.on(start), []); // eslint-disable-line react-hooks/exhaustive-deps

  useEffect(() => () => files.forEach((f) => f.url && URL.revokeObjectURL(f.url)), []); // eslint-disable-line react-hooks/exhaustive-deps

  const add = (list: FileList | File[]) => {
    const next: Attachment[] = Array.from(list).map((file) => ({ key: nextKey++, file, url: file.type.startsWith('image/') ? URL.createObjectURL(file) : undefined }));
    setFiles((f) => [...f, ...next]);
    for (const a of next) {
      void prepare(a.file)
        .catch((e): Prepared => ({ blob: a.file, name: a.file.name || 'file', kind: 'other', error: `Couldn't read this file (${errorText(e)}).` }))
        .then((prepared) => setFiles((all) => all.map((x) => (x.key === a.key ? { ...x, prepared } : x))));
    }
  };

  // The Paste button: images on the clipboard (a screenshot, a copied photo).
  const pasteFromClipboard = async () => {
    try {
      const found: File[] = [];
      for (const item of await navigator.clipboard.read()) {
        const type = item.types.find((t) => t.startsWith('image/'));
        if (type) found.push(namedPaste(await item.getType(type), found.length));
      }
      if (found.length) add(found);
      else app.toast('No image on the clipboard: copy a photo or take a screenshot first');
    } catch {
      app.toast("Couldn't read the clipboard: paste into the message box instead", 'error');
    }
  };

  // The add menu closes on a tap outside it or Escape.
  useEffect(() => {
    if (!addMenu) return;
    const down = (e: PointerEvent) => { if (!addWrap.current?.contains(e.target as Node)) setAddMenu(false); };
    const key = (e: KeyboardEvent) => { if (e.key === 'Escape') setAddMenu(false); };
    document.addEventListener('pointerdown', down);
    document.addEventListener('keydown', key);
    return () => { document.removeEventListener('pointerdown', down); document.removeEventListener('keydown', key); };
  }, [addMenu]);
  const pick = (run: () => void) => () => { setAddMenu(false); run(); };

  // Pasting anywhere in the chat (not only in the box) attaches what's pasted.
  useEffect(() => {
    const onPaste = (e: ClipboardEvent) => {
      if (!e.clipboardData || e.defaultPrevented) return;
      const t = e.target as HTMLElement | null;
      if (t && t !== box.current && (t.closest('input, textarea, [contenteditable="true"]'))) return;
      if (!t?.closest('.composer, .api-chat, .assistant-pane') && t !== document.body) return;
      const pasted = pastedFiles(e.clipboardData);
      if (pasted.length) { e.preventDefault(); add(pasted.map((f, i) => (f.name && f.name !== 'image.png' ? f : namedPaste(f, i)))); }
    };
    document.addEventListener('paste', onPaste);
    return () => document.removeEventListener('paste', onPaste);
  }, []); // eslint-disable-line react-hooks/exhaustive-deps

  const preparing = files.some((f) => !f.prepared);
  const problem = preparing ? null : messageProblem(files.map((f) => f.prepared!));

  const send = async (override?: string) => {
    const typed = (override ?? text).trim();
    if (!typed && files.length === 0) return;
    if (preparing || problem) return;
    const prompt = about && !override ? `${aboutLine(about, (id) => app.member(id)?.name ?? id)}\n${typed}` : typed;
    setBusy(true);
    try {
      const uploaded: ChatFile[] = [];
      for (const { prepared: p } of files) {
        const info = await api.upload(p!.blob, p!.name);
        uploaded.push({ blob: p!.blob, name: p!.name, path: info.sourceRef, importId: info.importId, kind: p!.kind, text: p!.text, unreadable: p!.unreadable });
      }
      apiChat.send(prompt, uploaded);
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
            {about.kind === 'day' ? <b>{longDayLabel(dayDate(about.date))}</b>
              : about.kind === 'date' ? <AboutDate item={about.item} />
              : about.kind === 'holiday' ? <><b>{about.name}</b><span className="muted">{dayLabel(dayDate(about.date))}</span></>
              : <AboutEvent occ={about.occ} />}
            <button className="link" onClick={() => setAbout(null)} aria-label={`Not about ${aboutName(about)}`}><X aria-hidden /></button>
          </div>
          <SlideAway hidden={keyboard}><div className="quick">
            {(about.kind === 'day' ? dayStarters : about.kind === 'date' ? dateStarters : about.kind === 'holiday' ? holidayStarters : eventStarters).map((q) => <button key={q.label} className="qbtn" disabled={busy} onClick={() => start(q.text)}>{q.label}</button>)}
          </div></SlideAway>
        </>
      ) : (
        <SlideAway hidden={keyboard}><div className="quick">
          {quick.map((q) => <button key={q.label} className="qbtn" disabled={busy} onClick={() => void send(q.text)}>{q.label}</button>)}
          <button className="qbtn" onClick={() => picker.current?.click()}>Import…</button>
        </div></SlideAway>
      )}
      {files.length > 0 && (
        <div className="attachments">
          {files.map((f) => (
            <span key={f.key} className={`att ${f.prepared?.error ? 'att-error' : ''}`} title={f.prepared?.error ?? f.prepared?.warning ?? undefined}>
              {f.url ? <img src={f.url} alt="" /> : <span className="file-ico"><FileText aria-hidden /></span>}
              <span className="att-name">{f.file.name || 'photo'}{!f.prepared && <span className="muted"> · checking…</span>}</span>
              <button className="link" onClick={() => setFiles((all) => all.filter((x) => x.key !== f.key))} aria-label="Remove"><X aria-hidden /></button>
              {(f.prepared?.error || f.prepared?.warning) && <span className="att-note">{f.prepared.error ?? f.prepared.warning}</span>}
            </span>
          ))}
        </div>
      )}
      {problem && <p className="att-problem" role="alert">{problem}</p>}
      <div className="compose-row">
        <div className="compose-add" ref={addWrap}>
          <button className={`icon-btn ${addMenu ? 'open' : ''}`} title="Add a photo, file or pasted image" aria-label="Add a photo, file or pasted image"
            aria-haspopup="menu" aria-expanded={addMenu} onClick={() => setAddMenu((m) => !m)}><Plus aria-hidden /></button>
          {addMenu && (
            <div className="add-menu" role="menu">
              <button role="menuitem" className="menu-item" onClick={pick(() => camera.current?.click())}><Camera aria-hidden /> Take a photo</button>
              <button role="menuitem" className="menu-item" onClick={pick(() => picker.current?.click())}><Paperclip aria-hidden /> Attach files<span className="muted"> · photos, PDFs, calendars, emails</span></button>
              {canReadClipboard && <button role="menuitem" className="menu-item" onClick={pick(() => void pasteFromClipboard())}><ClipboardPaste aria-hidden /> Paste an image</button>}
            </div>
          )}
        </div>
        <textarea
          ref={box}
          rows={2}
          placeholder={about?.kind === 'event' ? `What about ${about.occ.title}? e.g. "move it to 4pm" or "Kristen drives"`
            : about ? `What about ${aboutName(about)}?` : files.length ? 'Add a hint, e.g. "only the no-school days" (optional)' : 'Ask about free time, add events, or paste a screenshot…'}
          value={text}
          onChange={(e) => setText(e.target.value)}
          onKeyDown={(e) => {
            if (e.key === 'Enter' && !e.shiftKey && !e.nativeEvent.isComposing) { e.preventDefault(); void send(); }
            if (e.key === 'Escape' && about && !text) setAbout(null);
          }}
        />
        <button className="btn primary" disabled={busy || preparing || !!problem || (!text.trim() && files.length === 0)} onClick={() => void send()}>{busy ? '…' : 'Send'}</button>
      </div>
      <input ref={picker} type="file" hidden multiple accept="image/*,.pdf,.ics,.txt,.csv,.eml,.docx,.xlsx,.xls" onChange={(e) => { if (e.target.files) add(e.target.files); e.target.value = ''; }} />
      <input ref={camera} type="file" hidden accept="image/*" capture="environment" onChange={(e) => { if (e.target.files) add(e.target.files); e.target.value = ''; }} />
    </div>
  );
}

function AboutDate({ item }: { item: ImportantDate }) {
  return (
    <>
      <b>{item.title}</b>
      <span className="muted">{relativeDays(item.daysAway)} · {dayLabel(dayDate(item.date.slice(0, 10)))}</span>
    </>
  );
}

function AboutEvent({ occ }: { occ: Occ }) {
  return (
    <>
      <b>{occ.title}</b>
      <span className="muted">{dayLabel(parse(occ.start))} {occ.allDay ? range(occ.start, occ.end, true) : range(occ.start, occ.end)}</span>
    </>
  );
}
