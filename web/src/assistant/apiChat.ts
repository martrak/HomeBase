import { useSyncExternalStore } from 'react';
import { api, ApiError, type Proposal } from '../api';
import { subscribe, type RealtimeStatus, type Subscription } from '../realtime';
import type { UiCommand } from '../state';
import type { AttachmentKind } from '../imports/prepare';
import { uiBus } from './uiBus';

/**
 * The chat pane's client for the assistant, which runs on the server. Sending a message queues a turn
 * (POST /api/assistant/turns); the reply streams on this user's own realtime channel, /users/{id}/turns, and the
 * conversation is saved there too, so a reload or a phone coming back from the background picks it up again
 * (GET /api/assistant/conversations/current). No Claude key or SDK is in the browser.
 */

export type ChatItem =
  | { kind: 'user'; text: string; files: string[] }
  | { kind: 'notice'; text: string }
  | { kind: 'assistant'; text: string }
  | { kind: 'tool'; id?: string; name: string; input: string; isError?: boolean; done: boolean }
  /**
   * Proposals a propose_* call made, shown as cards in the tray (summaries cover until the list loads). `status` is
   * what the call left it as: pending, or applied in auto mode.
   */
  | { kind: 'proposals'; items: ProposalRef[] }
  | { kind: 'error'; text: string }
  /** The assistant ended the conversation here: what comes after is a fresh chat for Claude. */
  | { kind: 'end' }
  /**
   * What a proposal card became once it was decided: an "Added" note, or (`outcome`: rejected, reverted, ...) a
   * struck-through one. `proposal` is there while it's live in this page (it carries the prompts for adding more
   * detail); a reloaded one has only its summary.
   */
  | { kind: 'accepted'; summary: string; type: string; id?: string; outcome?: string; proposal?: Proposal };

/**
 * The user's latest message, while its reply settles which proposal cards stay. Replying instead of accepting
 * rejects this chat's waiting proposals (the server does it as the turn starts): `held` are their IDs, kept on screen
 * until the reply shows whether a follow-up takes each one's place. `arrived` are the proposals the reply made, in
 * order; `done` is set once it finished.
 */
export interface Reply { held: string[]; arrived: string[]; done: boolean }

export interface ProposalRef { id: string; summary: string; type?: string; status?: string }

/**
 * `cost` is the estimated US$ spent on this conversation, shown only when `showCost` (the server's choice: off in the
 * cloud); `configured` is false when the server has no Claude key.
 */
export interface ChatState { items: ChatItem[]; busy: boolean; cost: number; showCost: boolean; configured: boolean; reply: Reply | null; auto: boolean }

/** A file the user attached, prepared (prepare.ts) and uploaded; `path` is its source_ref, "import:<id>". */
export interface ChatFile { blob: Blob; name: string; path: string; importId: number; kind: AttachmentKind; text?: string; unreadable?: boolean }

/** Proposals that arrived live in this page (not loaded with it), so the pane can ease them in. */
export const arrivedProposals = new Set<string>();

interface Queued { text: string; files: ChatFile[]; notice: boolean; display: ChatItem }

/**
 * Reviews where everything was accepted. They don't start a turn of their own (the card turns into follow-up
 * suggestions instead of Claude replying): they go to Claude ahead of the user's next message.
 */
let heldReviews: string[] = [];
/**
 * Notes for the cards decided since the user's last message. The tray shows them (each card turned into its note in
 * place); the next message moves them into the conversation ahead of it and saves them with it.
 */
let unsaved: Extract<ChatItem, { kind: 'accepted' }>[] = [];
/** Proposals that already have a note, so none gets two. */
const noted = new Set<string>();

type TurnEvent =
  | { type: 'turn'; turnId: number; status: string }
  | { type: 'text'; turnId: number; delta: string }
  | { type: 'tool'; turnId: number; id: string; name: string; input: string; state: 'start' | 'done'; isError?: boolean }
  | { type: 'proposals'; turnId: number; items: ProposalRef[] }
  | { type: 'ui'; turnId: number; command: UiCommand }
  | { type: 'done'; turnId: number; status: string; error?: string | null; cost: number; conversationCost: number; ended?: boolean };

const EVENT_TYPES = ['turn', 'text', 'tool', 'proposals', 'ui', 'done'];

// ------------------------------------------------------------------ store

const AUTO_KEY = 'homebase.assistant.auto';
const savedAuto = () => { try { return localStorage.getItem(AUTO_KEY) === '1'; } catch { return false; } };

let state: ChatState = { items: [], busy: false, cost: 0, showCost: false, configured: true, reply: null, auto: savedAuto() };
/** The latest status of each proposal, from the pane's list (the chat's own copies are as they were made). */
let live = new Map<string, Proposal>();
const queue: Queued[] = [];
const listeners = new Set<() => void>();
/** The turn running now (this tab's or another of this user's tabs). */
let running: number | null = null;
/** Turns this tab started: only those move this tab's calendar (show_date, highlight). */
const mine = new Set<number>();
/** True between sending a turn and learning its ID, so its first events aren't taken for another tab's. */
let starting = false;
let generation = 0;
let sub: Subscription | null = null;
let subUser: number | null = null;
let wasDown = false;

function set(next: Partial<ChatState>) {
  state = { ...state, ...next };
  listeners.forEach((fn) => fn());
}
const push = (item: ChatItem) => set({ items: [...state.items, item] });

export function useChat(): ChatState {
  return useSyncExternalStore((fn) => { listeners.add(fn); return () => { listeners.delete(fn); }; }, () => state);
}

export function formatCost(usd: number): string {
  return usd < 0.01 ? `$${usd.toFixed(4)}` : `$${usd.toFixed(2)}`;
}

export const apiChat = {
  /** Loads this user's conversation and follows their turn channel. Safe to call on every render. */
  connect(userId: number) {
    if (subUser === userId) return;
    sub?.close();
    subUser = userId;
    sub = subscribe(`/users/${userId}/turns`, (type, data) => onEvent({ type, ...(data as object) } as TurnEvent), onStatus, EVENT_TYPES);
    void load();
  },
  /** Sends (or queues, while a reply is running) a message from the user. */
  send(text: string, files: ChatFile[] = []) {
    queue.push({ text, files, notice: false, display: { kind: 'user', text, files: files.map((f) => f.name) } });
    void drain();
  },
  /** A [Homebase] note from the app, e.g. a review result. Only sent when a conversation is under way. */
  notify(text: string) {
    if (!underWay()) return;
    const earlier = takeHeldReviews();
    queue.push({ text: earlier ? `${earlier}\n${text}` : text, files: [], notice: true, display: { kind: 'notice', text } });
    void drain();
  },
  /** A review where everything was accepted: Claude hears about it with the next message, not in a turn of its own. */
  holdReview(text: string) {
    if (underWay()) heldReviews.push(text);
  },
  /**
   * Auto mode, this device's choice: the next message's proposals are applied as they're made (care plans still wait
   * for review), with Revert on the card.
   */
  setAuto(auto: boolean) {
    try { localStorage.setItem(AUTO_KEY, auto ? '1' : '0'); } catch { /* private mode: it holds until reload */ }
    set({ auto });
  },
  /** The pane's proposal list, for the latest statuses. */
  track(proposals: Proposal[]) {
    live = new Map(proposals.map((p) => [p.id, p]));
  },
  /**
   * A card was decided (accepted, rejected, reverted, ...) and turned into its note in the tray: the note goes into the
   * conversation with the next message.
   */
  decided(p: Proposal) {
    if (noted.has(p.id)) return;
    noted.add(p.id);
    unsaved.push({ kind: 'accepted', summary: p.summary, type: p.type, id: p.id, outcome: outcomeOf(p.status), proposal: p });
  },
  /** The End conversation button: the divider goes in now, and the next message starts a fresh chat. */
  async end() {
    const items = state.items;
    if (state.busy || items.length === 0 || items[items.length - 1]?.kind === 'end') return;
    // The tray's notes and applied cards go into the conversation ahead of the divider.
    settleApplied();
    flushNotes();
    set({ items: [...state.items, { kind: 'end' }] });
    heldReviews = [];
    unsaved = [];
    try { await api.endConversation(); } catch (e) { set({ items }); push({ kind: 'error', text: describe(e) }); }
  },
  /**
   * Reopen on the latest end-of-conversation divider: the next message carries on the conversation before it.
   * With messages after the divider, `discard` (the user confirmed) deletes them.
   */
  async keepGoing(discard = false) {
    const items = state.items;
    const at = items.map((it) => it.kind).lastIndexOf('end');
    if (at < 0 || state.busy) return;
    set({ items: items.slice(0, at) });
    try {
      await api.continueConversation(discard);
      if (discard) await load();
    } catch (e) {
      set({ items });
      push({ kind: 'error', text: describe(e) });
    }
  },
  stop() {
    queue.length = 0;
    if (running !== null) api.cancelTurn(running).catch(() => {});
  },
};

async function load() {
  const gen = generation;
  try {
    const c = await api.currentConversation();
    if (gen !== generation || starting) return;
    running = c.runningTurnId ?? null;
    // Notes since the last message aren't saved yet: the tray keeps showing them.
    set({ items: c.items, cost: c.cost, showCost: c.showCost ?? true, configured: c.configured, busy: running !== null });
  } catch {
    /* the chat starts empty; the next message works anyway */
  }
}

function onStatus(status: RealtimeStatus) {
  if (status === 'open' && wasDown) void load(); // catch up on whatever streamed while the connection was down
  wasDown = status !== 'open';
}

async function drain() {
  if (state.busy || queue.length === 0) return;
  const gen = generation;
  const next = queue.shift()!;
  // A message (not an app note) answers this chat's waiting proposals: the server rejects them as the turn starts.
  // Cards applied in auto mode aren't waiting: they become "Added" notes. Those and the notes of cards decided since
  // the last message move from the tray into the conversation, ahead of the message, in the same place.
  if (!next.notice) {
    settleApplied();
    flushNotes();
    set({ reply: { held: currentChatProposals(state.items).filter((id) => (live.get(id)?.status ?? 'pending') === 'pending'), arrived: [], done: false } });
  }
  push(next.display);
  set({ busy: true });
  starting = true;
  const reviewNote = next.notice ? null : takeHeldReviews();
  // Notes are saved with the user's messages (the tray still shows them during an app note's turn).
  const accepted = next.notice ? [] : unsaved;
  if (!next.notice) unsaved = [];
  try {
    const r = await api.startTurn({
      text: next.text,
      notice: next.notice,
      auto: state.auto,
      reviewNote,
      accepted: accepted.map((a) => ({ summary: a.summary, type: a.type, id: a.id, outcome: a.outcome })),
      files: next.files.map((f) => ({ importId: f.importId, text: f.text ?? null, unreadable: f.unreadable ?? false })),
    });
    if (gen !== generation) return;
    if (!r) { set({ busy: false }); void drain(); return; } // a note with no conversation to go to
    if (r.ended) {
      // The conversation had gone idle: the server put the divider in ahead of this message.
      const at = state.items.lastIndexOf(next.display);
      if (at >= 0 && state.items[at - 1]?.kind !== 'end') set({ items: [...state.items.slice(0, at), { kind: 'end' }, ...state.items.slice(at)] });
    }
    mine.add(r.turnId);
    running = r.turnId;
  } catch (e) {
    if (reviewNote) heldReviews.unshift(reviewNote); // still owed to Claude
    unsaved = [...accepted, ...unsaved];
    if (gen !== generation) return;
    queue.length = 0;
    push({ kind: 'error', text: describe(e) });
    set({ busy: false, reply: state.reply && { ...state.reply, done: true } });
  } finally {
    starting = false;
  }
}

function onEvent(e: TurnEvent) {
  if (e.type === 'turn') {
    // Another tab of this user's started it: load the conversation to show their message too.
    if (!starting && e.turnId !== running) { running = e.turnId; void load(); }
    set({ busy: true });
    return;
  }
  if (!starting && running !== null && e.turnId !== running) return;
  switch (e.type) {
    case 'text': {
      const last = state.items[state.items.length - 1];
      if (last?.kind === 'assistant') set({ items: [...state.items.slice(0, -1), { ...last, text: last.text + e.delta }] });
      else push({ kind: 'assistant', text: e.delta });
      break;
    }
    case 'tool':
      if (e.state === 'start') push({ kind: 'tool', id: e.id, name: e.name, input: e.input, done: false });
      else set({ items: state.items.map((it) => (it.kind === 'tool' && it.id === e.id ? { ...it, done: true, isError: e.isError } : it)) });
      break;
    case 'proposals':
      for (const p of e.items) arrivedProposals.add(p.id);
      push({ kind: 'proposals', items: e.items });
      if (state.reply && !state.reply.done) set({ reply: { ...state.reply, arrived: [...state.reply.arrived, ...e.items.map((p) => p.id)] } });
      break;
    case 'ui':
      if (mine.has(e.turnId)) uiBus.emit(e.command);
      break;
    case 'done': {
      const items = state.items.map((it) => (it.kind === 'tool' && !it.done ? { ...it, done: true, isError: true } : it));
      if (e.status !== 'done') items.push({ kind: 'error', text: e.error ?? 'Stopped.' });
      if (e.ended) items.push({ kind: 'end' });
      running = null;
      mine.delete(e.turnId);
      set({ items, busy: false, cost: e.conversationCost, reply: state.reply && { ...state.reply, done: true } });
      void drain();
      break;
    }
  }
}

/** A conversation is under way: something in it, and not ended (app notes don't start one). */
function underWay() {
  if (state.items.length === 0 && queue.length === 0) return false;
  return !(state.items[state.items.length - 1]?.kind === 'end' && queue.length === 0);
}

function takeHeldReviews(): string | null {
  const text = heldReviews.join('\n');
  heldReviews = [];
  return text || null;
}

/**
 * Applied cards in the tray (auto mode): those the latest replies made, since the user's last message. Once the user
 * writes again they're done with: each becomes an "Added" note in the conversation.
 */
export function appliedInChat(items: ChatItem[]): Set<string> {
  const ids = new Set<string>();
  for (const it of items) {
    if (it.kind === 'user' || it.kind === 'end') ids.clear();
    else if (it.kind === 'proposals') for (const m of it.items) if (m.status === 'applied') ids.add(m.id);
  }
  return ids;
}

/** The applied cards are done with: an "Added" note for each one still applied (a reverted one has its note already). */
function settleApplied() {
  for (const id of appliedInChat(state.items)) {
    const p = live.get(id);
    if (p && p.status !== 'applied') continue;
    const ref = state.items.flatMap((it) => (it.kind === 'proposals' ? it.items : [])).find((m) => m.id === id)!;
    apiChat.decided(p ?? ({ id, summary: ref.summary, type: ref.type ?? 'create_event', status: 'applied' } as Proposal));
  }
}

/** The notes the tray shows go into the conversation (the tray drops them in the same update, so nothing moves). */
function flushNotes() {
  const fresh = unsaved.filter((n) => !state.items.includes(n));
  if (fresh.length) set({ items: [...state.items, ...fresh] });
}

/** How a decided proposal ended, for its note: nothing when it went ahead. */
export function outcomeOf(status: string): string | undefined {
  return status === 'accepted' || status === 'auto_accepted' || status === 'applied' ? undefined : status;
}

/** IDs of the notes decided since the last message (the tray shows them until then). */
export const unsavedNoteIds = () => unsaved.map((n) => n.id!);

/** Proposals made since the latest end-of-conversation divider: the ones a reply now answers (as the server sees it). */
function currentChatProposals(items: ChatItem[]): string[] {
  const ids: string[] = [];
  for (const it of items) {
    if (it.kind === 'end') ids.length = 0;
    else if (it.kind === 'proposals') for (const m of it.items) if (!ids.includes(m.id)) ids.push(m.id);
  }
  return ids;
}

function describe(err: unknown): string {
  if (err instanceof ApiError) return err.message;
  return err instanceof Error ? err.message : String(err);
}
