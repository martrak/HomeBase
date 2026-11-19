import { shrinkImage } from './shrinkImage';
import type { ConvertRequest, ConvertResponse } from './convert.worker';

/**
 * Gets an attachment ready before anything is uploaded: images shrunk, Word and Excel converted to text, PDF
 * pages counted, and every limit checked. Over a limit the file is refused with what to do instead; text is
 * never cut off quietly, because a truncated schedule would make Claude miss events without anyone noticing.
 */

const MB = 1024 * 1024;
export const LIMITS = {
  /** Per file and per message, measured on what's uploaded (after shrinking). */
  fileBytes: 10 * MB,
  messageBytes: 10 * MB,
  /** Before conversion: stops parsing a file that would freeze the page. */
  docxBytes: 10 * MB,
  xlsxBytes: 5 * MB,
  textBytes: 1 * MB,
  /** Converted text sent to Claude. */
  textChars: 100_000,
  messageChars: 200_000,
  pdfPages: 50,
  pdfWarnPages: 20,
};

export type AttachmentKind = 'image' | 'pdf' | 'docx' | 'xlsx' | 'text' | 'other';

export interface Prepared {
  /** What's uploaded and stored. For images, the shrunk copy. */
  blob: Blob;
  name: string;
  kind: AttachmentKind;
  /** Converted text sent to Claude instead of the file (Word, Excel, text files). */
  text?: string;
  /** Uploaded, but Claude can't read it (HEIC outside Safari). */
  unreadable?: boolean;
  warning?: string;
  error?: string;
}

const TEXT_EXT = /\.(ics|txt|csv|eml)$/i;

export function kindOf(file: File): AttachmentKind {
  const n = file.name.toLowerCase();
  if (file.type.startsWith('image/') || /\.(png|jpe?g|gif|webp|heic)$/.test(n)) return 'image';
  if (file.type === 'application/pdf' || n.endsWith('.pdf')) return 'pdf';
  if (n.endsWith('.docx')) return 'docx';
  if (n.endsWith('.xlsx') || n.endsWith('.xls')) return 'xlsx';
  if (TEXT_EXT.test(n) || file.type.startsWith('text/')) return 'text';
  return 'other';
}

/** Sizes over a limit round up, so "10.1 MB" never shows as the 10 MB limit itself. */
const mb = (bytes: number) => `${(Math.ceil((bytes / MB) * 10) / 10).toFixed(1).replace(/\.0$/, '')} MB`;
const thousands = (n: number) => n.toLocaleString('en-US');

export async function prepare(file: File): Promise<Prepared> {
  const name = file.name || 'photo.jpg';
  const kind = kindOf(file);
  const base = { blob: file as Blob, name, kind };

  if (name.toLowerCase().endsWith('.doc')) return { ...base, error: 'Old Word files (.doc) can\'t be read. Save it as PDF or .docx and try again.' };

  switch (kind) {
    case 'image': {
      const shrunk = await shrinkImage(file);
      if (!shrunk) return { ...base, unreadable: true, warning: "Claude can't read this image format; it'll be kept as the source. A PNG or JPEG works best.", ...tooBig(file.size) };
      const ext = shrunk.type === 'image/png' ? '.png' : shrunk.type === 'image/jpeg' ? '.jpg' : '';
      const renamed = ext && !name.toLowerCase().endsWith(ext) && shrunk !== file ? name.replace(/\.[^.]+$/, '') + ext : name;
      return { ...base, blob: shrunk, name: renamed, ...tooBig(shrunk.size) };
    }
    case 'pdf': {
      if (file.size > LIMITS.fileBytes) return { ...base, ...tooBig(file.size) };
      const pages = await pdfPages(file);
      if (pages > LIMITS.pdfPages) return { ...base, error: `This PDF has ${pages} pages; the limit is ${LIMITS.pdfPages}. Send just the pages you need, or a screenshot.` };
      return { ...base, warning: pages > LIMITS.pdfWarnPages ? `${pages} pages: every page costs time to read. Fewer pages works better.` : undefined };
    }
    case 'docx': {
      if (file.size > LIMITS.docxBytes) return { ...base, error: `This document is ${mb(file.size)}; the limit is ${mb(LIMITS.docxBytes)}. Send the pages you need as a PDF or a screenshot.` };
      const r = await convert('docx', file);
      if (!r.ok) return { ...base, error: `Couldn't read this document (${r.error}).` };
      if (r.text.length > LIMITS.textChars) return { ...base, error: 'This document is too long for the assistant. Send the pages you need as a PDF or a screenshot.' };
      return { ...base, text: r.text, ...tooBig(file.size) };
    }
    case 'xlsx': {
      if (file.size > LIMITS.xlsxBytes) return { ...base, error: `This workbook is ${mb(file.size)}; the limit is ${mb(LIMITS.xlsxBytes)}. Save just the sheet you need and try again.` };
      const r = await convert('xlsx', file);
      if (!r.ok) return { ...base, error: `Couldn't read this workbook (${r.error}).` };
      if (!r.text) return { ...base, error: 'This workbook has no data in its visible sheets.' };
      if (r.text.length > LIMITS.textChars) {
        const sizes = (r.sheets ?? []).map((s) => `${s.name}: ${thousands(s.chars)} characters`).join('; ');
        return { ...base, error: `This workbook is too large. Save just the sheet you need (${sizes}) and try again.` };
      }
      return { ...base, text: r.text, ...tooBig(file.size) };
    }
    case 'text': {
      if (file.size > LIMITS.textBytes) return { ...base, error: `This file is over ${mb(LIMITS.textBytes)}, the limit for text files. Send the part you need.` };
      const text = await file.text();
      if (text.length > LIMITS.textChars) return { ...base, error: 'This file is too long for the assistant. Send the part you need.' };
      return { ...base, text };
    }
    default:
      return { ...base, error: "Can't attach this kind of file. Images, PDFs, Word, Excel, .ics, .txt, .csv and .eml work." };
  }
}

function tooBig(size: number): { error?: string } {
  return size > LIMITS.fileBytes ? { error: `This file is ${mb(size)}; the limit is ${mb(LIMITS.fileBytes)} a file.` } : {};
}

/** Checks the attachments of one message together; returns why it can't be sent, or null. */
export function messageProblem(items: Prepared[]): string | null {
  if (items.some((p) => p.error)) return 'Remove the files that can\'t be sent.';
  const bytes = items.reduce((n, p) => n + p.blob.size, 0);
  if (bytes > LIMITS.messageBytes) return `Attachments are ${mb(bytes)}; the limit is ${mb(LIMITS.messageBytes)} per message. Remove some or send them separately.`;
  const chars = items.reduce((n, p) => n + (p.text?.length ?? 0), 0);
  if (chars > LIMITS.messageChars) return `The attached text is ${thousands(chars)} characters; the limit is ${thousands(LIMITS.messageChars)} per message. Send the files separately.`;
  return null;
}

// ------------------------------------------------------------------ workers and libraries, loaded on demand

let worker: Worker | null = null;
let nextId = 1;
const waiting = new Map<number, (r: ConvertResponse) => void>();

function convert(kind: ConvertRequest['kind'], file: File): Promise<ConvertResponse> {
  if (!worker) {
    worker = new Worker(new URL('./convert.worker.ts', import.meta.url), { type: 'module' });
    worker.onmessage = (ev: MessageEvent<ConvertResponse>) => { waiting.get(ev.data.id)?.(ev.data); waiting.delete(ev.data.id); };
  }
  const id = nextId++;
  return file.arrayBuffer().then((buffer) => new Promise<ConvertResponse>((resolve) => {
    waiting.set(id, resolve);
    worker!.postMessage({ id, kind, buffer } satisfies ConvertRequest, [buffer]);
  }));
}

async function pdfPages(file: File): Promise<number> {
  const pdfjs = await import('pdfjs-dist');
  pdfjs.GlobalWorkerOptions.workerSrc = new URL('pdfjs-dist/build/pdf.worker.min.mjs', import.meta.url).href;
  const task = pdfjs.getDocument({ data: new Uint8Array(await file.arrayBuffer()) });
  try { return (await task.promise).numPages; } finally { await task.destroy(); }
}
