/// <reference lib="webworker" />
/**
 * Converts Word and Excel files to text for the assistant, off the main thread so a large file can't freeze
 * the page. The libraries load only when such a file is attached.
 *  - Word (.docx): mammoth's HTML with images dropped and only heading and table tags kept; other blocks become lines.
 *  - Excel (.xlsx/.xls): one CSV block per visible sheet that has data, empty rows and columns dropped, dates as
 *    dates (not Excel serial numbers), formulas as their last calculated values.
 */

export type ConvertRequest = { id: number; kind: 'docx' | 'xlsx'; buffer: ArrayBuffer };
export type ConvertResponse =
  | { id: number; ok: true; text: string; sheets?: { name: string; chars: number }[] }
  | { id: number; ok: false; error: string };

const post = (r: ConvertResponse) => (self as unknown as DedicatedWorkerGlobalScope).postMessage(r);

self.onmessage = async (ev: MessageEvent<ConvertRequest>) => {
  const { id, kind, buffer } = ev.data;
  try {
    if (kind === 'docx') post({ id, ok: true, text: await docxToText(buffer) });
    else post({ id, ok: true, ...(await xlsxToText(buffer)) });
  } catch (e) {
    post({ id, ok: false, error: e instanceof Error ? e.message : String(e) });
  }
};

async function docxToText(buffer: ArrayBuffer): Promise<string> {
  const mammoth = await import('mammoth');
  const { value } = await mammoth.convertToHtml({ arrayBuffer: buffer }, {
    convertImage: mammoth.images.imgElement(async () => ({ src: '' })),
  });
  return value
    .replace(/<img\b[^>]*>/gi, '')
    // Strip attributes from the tags kept; turn other block tags into line breaks; drop the rest.
    .replace(/<(\/?)(h[1-6]|table|thead|tbody|tr|td|th)\b[^>]*>/gi, '<$1$2>')
    .replace(/<\/?(p|li|ul|ol|br)\b[^>]*>/gi, '\n')
    .replace(/<(?!\/?(h[1-6]|table|thead|tbody|tr|td|th)>)[^>]+>/gi, '')
    .replace(/&nbsp;/g, ' ')
    .replace(/\n{3,}/g, '\n\n')
    .trim();
}

async function xlsxToText(buffer: ArrayBuffer): Promise<{ text: string; sheets: { name: string; chars: number }[] }> {
  const XLSX = await import('xlsx');
  // Date cells come back as Dates in this device's local time, holding the wall-clock date and time written in
  // the sheet; cellText reads them back with local getters, so no zone shift creeps in.
  const wb = XLSX.read(buffer, { type: 'array', cellDates: true });
  const hidden = new Set((wb.Workbook?.Sheets ?? []).filter((s) => s.Hidden).map((s) => s.name));
  const blocks: string[] = [];
  const sheets: { name: string; chars: number }[] = [];
  for (const name of wb.SheetNames) {
    if (hidden.has(name)) continue;
    // raw: the cells' values (formulas as their last result), so dates are real dates written as ISO,
    // not the sheet's display format ("12/5/26" is ambiguous).
    const rows = XLSX.utils.sheet_to_json<unknown[]>(wb.Sheets[name], { header: 1, raw: true, defval: '' })
      .map((r) => r.map(cellText))
      .filter((r) => r.some((c) => c !== ''));
    if (rows.length === 0) continue;
    const width = Math.max(...rows.map((r) => r.length));
    const keep = Array.from({ length: width }, (_, i) => rows.some((r) => (r[i] ?? '') !== ''));
    const csv = rows.map((r) => keep.map((k, i) => (k ? csvCell(r[i] ?? '') : null)).filter((c) => c !== null).join(',')).join('\n');
    const block = `<sheet name="${name.replace(/"/g, "'")}">\n${csv}\n</sheet>`;
    blocks.push(block);
    sheets.push({ name, chars: block.length });
  }
  return { text: blocks.join('\n\n'), sheets };
}

function cellText(c: unknown): string {
  if (c instanceof Date) {
    if (Number.isNaN(c.getTime())) return '';
    const two = (n: number) => String(n).padStart(2, '0');
    const date = `${c.getFullYear()}-${two(c.getMonth() + 1)}-${two(c.getDate())}`;
    // Excel stores seconds as fractions of a day; round to the minute so 17:29:59.9 reads 17:30.
    const minutes = Math.round((c.getHours() * 3600 + c.getMinutes() * 60 + c.getSeconds() + c.getMilliseconds() / 1000) / 60);
    const time = `${two(Math.floor(minutes / 60) % 24)}:${two(minutes % 60)}`;
    // Excel has no date-less time; a time-only cell is a date on 1899-12-30/31.
    if (date === '1899-12-30' || date === '1899-12-31') return time;
    return time === '00:00' ? date : `${date} ${time}`;
  }
  return String(c ?? '').trim();
}

function csvCell(v: string): string {
  return /[",\n]/.test(v) ? `"${v.replace(/"/g, '""')}"` : v;
}
