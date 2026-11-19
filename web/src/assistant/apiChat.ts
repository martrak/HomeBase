import Anthropic from '@anthropic-ai/sdk';
import type {
  BetaContentBlockParam, BetaImageBlockParam, BetaMessage, BetaMessageParam, BetaTool, BetaToolResultBlockParam, BetaToolUseBlock,
} from '@anthropic-ai/sdk/resources/beta/messages/messages';
import { useSyncExternalStore } from 'react';
import { api } from '../api';
import { addTotalCost, messageCost } from './apiCost';
import { getApiKey } from './apiKey';
import { SYSTEM_PROMPT } from './systemPrompt';
import { uiBus } from './uiBus';
import type { AttachmentKind } from '../imports/prepare';

/** Every request in API mode uses this model. */
export const MODEL = 'claude-haiku-5-5';
const MAX_TOKENS = 64000;
/** Tool rounds per user message before giving up, so a confused loop can't run forever. */
const MAX_ROUNDS = 25;

export type ChatItem =
  | { kind: 'user'; text: string; files: string[] }
  | { kind: 'notice'; text: string }
  | { kind: 'assistant'; text: string }
  | { kind: 'tool'; name: string; input: string; isError?: boolean; done: boolean }
  /** Proposals a propose_* call made, shown as cards in the chat (summaries cover until the list loads). */
  | { kind: 'proposals'; items: { id: string; summary: string }[] }
  | { kind: 'error'; text: string };

/** `cost` is the estimated US$ spent on this conversation. */
export interface ChatState { items: ChatItem[]; busy: boolean; cost: number }

/** A file the user attached, prepared (prepare.ts) and uploaded; `path` is its source_ref, "import:<id>". */
export interface ChatFile { blob: Blob; name: string; path: string; kind: AttachmentKind; text?: string; unreadable?: boolean }

interface Queued { text: string; display: ChatItem; files: ChatFile[] }

// ------------------------------------------------------------------ store

let state: ChatState = { items: [], busy: false, cost: 0 };
let history: BetaMessageParam[] = [];
const queue: Queued[] = [];
const listeners = new Set<() => void>();
let abort: AbortController | null = null;
let generation = 0;

function set(next: Partial<ChatState>) {
  state = { ...state, ...next };
  listeners.forEach((fn) => fn());
}
const push = (item: ChatItem) => set({ items: [...state.items, item] });
const replaceLast = (fn: (item: ChatItem) => ChatItem) => set({ items: [...state.items.slice(0, -1), fn(state.items[state.items.length - 1])] });

export function useChat(): ChatState {
  return useSyncExternalStore((fn) => { listeners.add(fn); return () => { listeners.delete(fn); }; }, () => state);
}

export const apiChat = {
  /** Sends (or queues, while a reply is running) a message from the user. */
  send(text: string, files: ChatFile[] = []) {
    queue.push({ text, files, display: { kind: 'user', text, files: files.map((f) => f.name) } });
    void drain();
  },
  /** A [Homebase] note from the app, e.g. a review result. Only sent when a conversation is under way. */
  notify(text: string) {
    if (history.length === 0 && queue.length === 0) return;
    queue.push({ text, files: [], display: { kind: 'notice', text } });
    void drain();
  },
  stop() {
    queue.length = 0;
    abort?.abort();
  },
  reset() {
    generation++;
    queue.length = 0;
    abort?.abort();
    history = [];
    set({ items: [], busy: false, cost: 0 });
  },
};

async function drain() {
  if (state.busy) return;
  const gen = generation;
  set({ busy: true });
  try {
    while (queue.length > 0 && gen === generation) {
      const next = queue.shift()!;
      push(next.display);
      await runTurn(next, gen);
    }
  } finally {
    if (gen === generation) set({ busy: false });
  }
}

// ------------------------------------------------------------------ one user turn

let toolsCache: Promise<BetaTool[]> | null = null;
function tools(): Promise<BetaTool[]> {
  toolsCache ??= api.assistantTools()
    .then((list) => list.map((t) => ({ ...t, eager_input_streaming: true })))
    .catch((e) => { toolsCache = null; throw e; });
  return toolsCache;
}

class TruncatedToolInput extends Error {}

async function runTurn(q: Queued, gen: number) {
  const key = getApiKey();
  if (!key) { push({ kind: 'error', text: 'No API key. Add one in Settings → Assistant.' }); return; }
  const client = new Anthropic({ apiKey: key, dangerouslyAllowBrowser: true });
  const start = history.length;
  abort = new AbortController();
  const signal = abort.signal;

  try {
    history.push({ role: 'user', content: await userContent(q) });
    const toolList = await tools();
    let jsonRetries = 0;

    for (let round = 0; round < MAX_ROUNDS; round++) {
      if (gen !== generation) return;
      let textStarted = false;
      const stream = client.beta.messages.stream({
        model: MODEL,
        max_tokens: MAX_TOKENS,
        system: SYSTEM_PROMPT,
        thinking: { type: 'adaptive' },
        output_config: { effort: 'medium' },
        cache_control: { type: 'ephemeral' },
        tools: toolList,
        messages: history,
      }, { signal });
      stream.on('text', (delta) => {
        if (gen !== generation) return;
        if (!textStarted) { textStarted = true; push({ kind: 'assistant', text: delta }); }
        else replaceLast((it) => (it.kind === 'assistant' ? { ...it, text: it.text + delta } : it));
      });

      let message: BetaMessage;
      try {
        message = await stream.finalMessage();
        jsonRetries = 0;
      } catch (err) {
        // With eager input streaming, a tool input that isn't valid JSON rejects here. Re-issue the turn
        // (nothing was appended); API errors and aborts are real failures.
        if (err instanceof Anthropic.APIError || signal.aborted || jsonRetries++ >= 2) throw err;
        continue;
      }
      const spent = messageCost(message);
      addTotalCost(spent);
      if (gen !== generation) return;
      set({ cost: state.cost + spent });

      if (message.stop_reason === 'refusal') {
        push({ kind: 'error', text: 'Claude declined to answer that.' });
        history.length = start; // a refused turn can't be continued; drop it
        return;
      }
      const uses = message.content.filter((b): b is BetaToolUseBlock => b.type === 'tool_use');
      if (message.stop_reason === 'max_tokens' && uses.length > 0) throw new TruncatedToolInput('The reply was cut off mid tool call.');
      history.push({ role: 'assistant', content: message.content });
      if (message.stop_reason === 'pause_turn') continue;
      if (uses.length === 0) return;

      // Run every tool the reply asked for, then answer them all in one user message.
      const results = await Promise.all(uses.map(async (u): Promise<BetaToolResultBlockParam> => {
        push({ kind: 'tool', name: u.name, input: JSON.stringify(u.input), done: false });
        let text: string;
        let isError = false;
        if (typeof u.input !== 'object' || u.input === null || Array.isArray(u.input)) {
          text = 'Tool input must be a JSON object.'; isError = true;
        } else {
          try {
            const r = await api.callTool(u.name, u.input as Record<string, unknown>);
            ({ text, isError } = r);
            if (r.ui && gen === generation) uiBus.emit(r.ui);
          } catch (e) {
            text = e instanceof Error ? e.message : String(e); isError = true;
          }
        }
        markTool(u.name, JSON.stringify(u.input), isError);
        if (!isError && u.name.startsWith('propose_') && gen === generation) {
          const made = proposalsIn(text);
          if (made.length) push({ kind: 'proposals', items: made });
        }
        return { type: 'tool_result', tool_use_id: u.id, content: text, ...(isError ? { is_error: true } : {}) };
      }));
      history.push({ role: 'user', content: results });
      if (signal.aborted) { push({ kind: 'error', text: 'Stopped.' }); return; }
    }
    push({ kind: 'error', text: `Stopped after ${MAX_ROUNDS} tool rounds.` });
  } catch (err) {
    if (gen !== generation) return;
    // Keep the history valid: drop this turn if it never finished.
    history.length = start;
    push({ kind: 'error', text: signal.aborted ? 'Stopped.' : describe(err) });
  } finally {
    abort = null;
    if (gen === generation && state.items.some((it) => it.kind === 'tool' && !it.done)) {
      set({ items: state.items.map((it) => (it.kind === 'tool' && !it.done ? { ...it, done: true, isError: true } : it)) });
    }
  }
}

/** The proposals listed in a propose_* tool result ({ proposals: [{ proposal_id, summary }] }). */
function proposalsIn(text: string): { id: string; summary: string }[] {
  try {
    const list: unknown = JSON.parse(text).proposals;
    if (!Array.isArray(list)) return [];
    return list
      .filter((p): p is { proposal_id: string; summary?: string } => typeof p?.proposal_id === 'string')
      .map((p) => ({ id: p.proposal_id, summary: p.summary ?? '' }));
  } catch {
    return [];
  }
}

function markTool(name: string, input: string, isError: boolean) {
  const items = [...state.items];
  for (let i = items.length - 1; i >= 0; i--) {
    const it = items[i];
    if (it.kind === 'tool' && !it.done && it.name === name && it.input === input) {
      items[i] = { ...it, done: true, isError };
      break;
    }
  }
  set({ items });
}

function describe(err: unknown): string {
  if (err instanceof Anthropic.AuthenticationError) return 'The API key was rejected. Check it in Settings → Assistant.';
  if (err instanceof Anthropic.RateLimitError) return 'Rate limited by the API. Try again in a moment.';
  if (err instanceof Anthropic.APIError) return `API error ${err.status ?? ''}: ${err.message}`;
  if (err instanceof Anthropic.APIConnectionError) return "Couldn't reach the Claude API.";
  return err instanceof Error ? err.message : String(err);
}

// ------------------------------------------------------------------ attachments

const IMAGE_TYPES = ['image/png', 'image/jpeg', 'image/gif', 'image/webp'] as const;
type ImageType = (typeof IMAGE_TYPES)[number];

/**
 * The user's message with its attachments. Each file was prepared before upload (prepare.ts): images are already
 * shrunk (what's stored is exactly what Claude sees), Word/Excel/text files arrive as their converted text.
 */
async function userContent(q: Queued): Promise<BetaContentBlockParam[] | string> {
  if (q.files.length === 0) return q.text;
  const blocks: BetaContentBlockParam[] = [];
  const listed: string[] = [];
  for (const f of q.files) {
    const { blob, name, path } = f;
    if (f.text !== undefined) {
      blocks.push({ type: 'text', text: `<file source_ref="${path}" name="${name}">\n${f.text}\n</file>` });
      listed.push(`- ${path} (${f.kind === 'docx' ? 'Word document' : f.kind === 'xlsx' ? 'spreadsheet' : 'text'}: ${name})`);
    } else if (f.kind === 'image') {
      if (!f.unreadable && (IMAGE_TYPES as readonly string[]).includes(blob.type)) {
        blocks.push({ type: 'image', source: { type: 'base64', media_type: blob.type as ImageType, data: await base64(blob) } } satisfies BetaImageBlockParam);
        listed.push(`- ${path} (image: ${name})`);
      } else {
        listed.push(`- ${path} (${name}: this image format can't be read; ask for a PNG or JPEG)`);
      }
    } else if (f.kind === 'pdf') {
      blocks.push({ type: 'document', source: { type: 'base64', media_type: 'application/pdf', data: await base64(blob) }, title: name });
      listed.push(`- ${path} (PDF: ${name})`);
    } else {
      listed.push(`- ${path} (${name}: unsupported file type)`);
    }
  }
  const ask = q.text.trim() || 'Import the events from these files.';
  blocks.push({ type: 'text', text: `${ask}\n\nAttached files (use each one's source_ref as source_ref):\n${listed.join('\n')}` });
  return blocks;
}

async function base64(file: Blob): Promise<string> {
  const url = await new Promise<string>((resolve, reject) => {
    const r = new FileReader();
    r.onload = () => resolve(String(r.result));
    r.onerror = () => reject(r.error);
    r.readAsDataURL(file);
  });
  return url.slice(url.indexOf(',') + 1);
}
