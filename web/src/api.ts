import type { ChatItem } from './assistant/apiChat';
import { auth } from './auth';

// Types mirror the host's JSON (camelCase properties, snake_case enum values).
// Times are household wall-clock strings: "2026-11-16T08:30:00".

export type Role = 'adult' | 'child' | 'caregiver' | 'friend';
export type Kind = 'normal' | 'care';
export type TransportMode = 'needs_ride' | 'self' | 'arranged';
export type Day = 'monday' | 'tuesday' | 'wednesday' | 'thursday' | 'friday' | 'saturday' | 'sunday';

export interface WorkBlock { days: Day[]; start: string; end: string; fromHome?: boolean }

export interface Member {
  id: string; name: string; aliases: string[]; color: string; role: Role;
  birthday?: string | null; workHours: WorkBlock[]; canStayAlone: boolean; canDrive: boolean;
}

export interface Place {
  id: string; name: string; address?: string | null; isHome: boolean;
  travelFromHome?: number | null; travelTo: Record<string, number>;
}

export interface CalendarEvent {
  id: string; title: string; members: string[]; start: string; end: string; allDay: boolean;
  /** All-day events: out all day (true) or only a marker (false). Null on older events. */
  busy?: boolean | null;
  recurrence?: string | null; exDates?: string[]; parentId?: string | null; originalStart?: string | null;
  placeId?: string | null; address?: string | null; travelIn?: number | null; travelOut?: number | null;
  kind: Kind; supervised: boolean; kidsAlong: boolean; transport?: TransportMode | null; transportNote?: string | null;
  driverOut?: string | null; driverBack?: string | null; notes?: string | null; category?: string | null;
  important: boolean; remindMinutes: number[]; source: string; sourceRef?: string | null;
  /** On the calendar subscription feed. Null: yes, except repeating supervised events. */
  inFeed?: boolean | null;
  /** What the assistant still asked about this event; marked on the calendar until cleared. */
  followUp?: string | null;
  /** Things to bring or do: before leaving home ("out") and before leaving the place ("back"). */
  checklist?: ChecklistItem[];
}

export interface ChecklistItem { id: string; text: string; leg: 'out' | 'back' }

export interface Occ {
  id: string; eventId: string; title: string; start: string; end: string; allDay: boolean; members: string[];
  busy?: boolean | null;
  /** Whether it blocks its members' time, after the fallbacks for older all-day events. */
  busyEffective: boolean;
  placeId?: string | null; address?: string | null; locationName?: string | null; kind: Kind; supervised: boolean;
  kidsAlong: boolean; important: boolean; category?: string | null; notes?: string | null; followUp?: string | null; recurring: boolean;
  transport?: TransportMode | null; driverOut?: string | null; driverBack?: string | null; source: string;
  leaveBy?: string | null; travelIn: number; travelOut: number; travelUnknown: boolean;
  /** Children in this event who are off for a holiday, so not going. */
  holidayOff?: string[];
  /** The time off behind holidayOff is part of a day (PTO): labelled "off", not "holiday". */
  offPartDay?: boolean;
  /** The event's checklist, ticked for this occurrence. */
  checklist?: (ChecklistItem & { done: boolean })[];
  /** Reminders: minutes before the start (reminders.ts reads them out). */
  remindMinutes?: number[];
}

export interface Problem {
  kind: 'overlap' | 'travel_infeasible' | 'care_gap' | 'ride_gap' | 'caregiver_overlap';
  start: string; end: string; members: string[]; children: string[]; occurrenceIds: string[];
  message: string; resolved: boolean; resolutionNote?: string | null; acceptedGapId?: string | null; leg?: string | null;
  /** Care gaps: each caregiver, free for the whole gap or busy (with what). */
  caregivers?: { id: string; free: boolean; busyWith?: string | null }[];
  /** Overlaps, travel and ride problems: the events involved, and the acceptance if it was marked fine. */
  eventIds?: string[]; acceptedProblemId?: string | null;
  /** On a proposal's problem: another pending proposal (its summary) that takes care of it if both are accepted. */
  coveredById?: string | null; coveredBy?: string | null;
}

export interface ImportantDate { date: string; title: string; kind: string; members: string[]; occurrenceId?: string | null; daysAway: number; age?: number | null }

export interface Ghost { proposalId: string; change: 'add' | 'remove'; occurrence: Occ }

export interface Agenda { from: string; to: string; occurrences: Occ[]; ghosts: Ghost[]; problems: Problem[]; important: ImportantDate[]; holidays: Holiday[] }

/** A holiday or day off. start/end are YYYY-MM-DD, end inclusive; startTime/endTime (HH:mm:ss) for part of one day. */
export interface Holiday { id: string; name: string; start: string; end: string; off: string[]; startTime?: string | null; endTime?: string | null }

/** A person's subscription links, each with its own key: which are set up. */
export type FeedLinkKind = 'calendar' | 'gaps' | 'widget';
export type FeedLinks = Record<FeedLinkKind, boolean>;
export interface Today { now: string; today: Occ[]; important: ImportantDate[]; problems: Problem[] }

export interface Settings {
  householdName: string; timeZone: string; wakingStart: string; wakingEnd: string; importantCategories: string[];
  importantLeadDays: number; proposalExpiryDays: number; trustedActions: string[]; travelBufferMinutes: number; wfhDriveMinutes: number;
  previousLocationWindowMinutes: number; allDayIsBusy: boolean; onboardingDone: boolean;
}

export interface Proposal {
  id: string; batchId: string; type: string; status: string; carePlan: boolean; createdAt: string; reviewedAt?: string | null;
  summary: string; draft?: CalendarEvent | null; targetId?: string | null; scope: string; changes?: Record<string, unknown> | null;
  before?: CalendarEvent | null; targetStart?: string | null; gap?: { children: string[]; start: string; end: string; note: string } | null;
  place?: Place | null; note?: string | null; member?: Member | null; problems: Problem[]; fixes: Problem[];
  uncertainMembers: string[]; beforeValues?: Record<string, unknown> | null; holiday?: Holiday | null; confidence?: string | null; sourceSnippet?: string | null; reason?: string | null; resultId?: string | null;
  /** What could still be added or refined, shown on the card (the assistant's questions about it). */
  pointers?: string[];
  /** Follow-up suggestions the card turns into once accepted; tapping one sends it to the assistant. */
  afterAccept?: string[];
}

export interface ChangeEntry { seq: number; at: string; actor: 'user' | 'assistant'; entity: string; entityId: string; action: string; summary: string; undone: boolean }


export interface Bootstrap {
  householdId: number; userId?: number | null;
  /** The household's version when this was read; changes after it arrive through sync. */
  version: number;
  settings: Settings; members: Member[]; places: Place[]; now: string; pending: number;
  trustable: string[]; palette: string[];
}

export class ApiError extends Error {
  constructor(public status: number, message: string) { super(message); }
}

/** A signed-in fetch: the access token goes along, and a 401 refreshes it and tries once more. */
export async function authedFetch(url: string, init: RequestInit = {}): Promise<Response> {
  const send = (token: string | null) => fetch(url, {
    ...init,
    credentials: 'same-origin',
    headers: { ...(init.headers as Record<string, string> | undefined), ...(token ? { Authorization: `Bearer ${token}` } : {}) },
  });
  let res = await send(await auth.token());
  if (res.status === 401) {
    const fresh = await auth.refresh();
    if (fresh) res = await send(fresh.accessToken);
    if (res.status === 401) auth.expired();
  }
  return res;
}

async function request<T>(method: string, url: string, body?: unknown): Promise<T> {
  const res = await authedFetch(url, {
    method,
    headers: body === undefined ? undefined : { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (!res.ok) {
    let message = res.statusText;
    try { message = (await res.json()).error ?? message; } catch { /* not JSON */ }
    throw new ApiError(res.status, message);
  }
  if (res.status === 204) return undefined as T;
  return res.json() as Promise<T>;
}

export const api = {
  bootstrap: () => request<Bootstrap>('GET', '/api/bootstrap'),
  agenda: (from: string, to: string) => request<Agenda>('GET', `/api/agenda?from=${from}&to=${to}`),
  today: () => request<Today>('GET', '/api/today'),

  saveMember: (m: Partial<Member>) => request<Member>('POST', '/api/members', m),
  deleteMember: (id: string) => request<void>('DELETE', `/api/members/${encodeURIComponent(id)}`),
  savePlace: (p: Partial<Place>) => request<Place>('POST', '/api/places', p),
  saveHoliday: (h: Holiday) => request<Holiday>('POST', '/api/holidays', h),
  deleteHoliday: (id: string) => request<void>('DELETE', `/api/holidays/${encodeURIComponent(id)}`),
  deletePlace: (id: string) => request<void>('DELETE', `/api/places/${encodeURIComponent(id)}`),

  getEvent: (id: string) => request<CalendarEvent>('GET', `/api/events/${encodeURIComponent(id)}`),
  createEvent: (e: Partial<CalendarEvent>) => request<CalendarEvent>('POST', '/api/events', e),
  updateOccurrence: (id: string, scope: string, e: Partial<CalendarEvent>) =>
    request<CalendarEvent>('PUT', `/api/occurrences/${encodeURIComponent(id)}?scope=${scope}`, e),
  tickChecklist: (occurrenceId: string, itemId: string, done: boolean) =>
    request<void>('POST', `/api/occurrences/${encodeURIComponent(occurrenceId)}/checklist/${encodeURIComponent(itemId)}`, { done }),
  deleteOccurrence: (id: string, scope: string) => request<void>('DELETE', `/api/occurrences/${encodeURIComponent(id)}?scope=${scope}`),

  acceptGap: (g: { children: string[]; start: string; end: string; note: string }) => request<unknown>('POST', '/api/gaps', g),
  reopenGap: (id: string) => request<void>('DELETE', `/api/gaps/${encodeURIComponent(id)}`),
  acceptProblem: (a: { kind: string; eventIds: string[]; leg?: string | null; date?: string | null; note: string }) => request<unknown>('POST', '/api/accepted-problems', a),
  reopenProblem: (id: string) => request<void>('DELETE', `/api/accepted-problems/${encodeURIComponent(id)}`),
  freeTime: (members: string[], from: string, to: string, minMinutes: number) =>
    request<{ members: string[]; slots: { start: string; end: string }[] }>('POST', '/api/free-time', { members, from, to, minMinutes }),

  proposals: (status?: string) => request<Proposal[]>('GET', `/api/proposals${status ? `?status=${status}` : ''}`),
  review: (accept: string[], reject: string[], edits?: Record<string, CalendarEvent>) =>
    request<{ accepted: number; rejected: number; failed: { summary: string; reason: string }[]; notice?: string | null }>('POST', '/api/proposals/review', { accept, reject, edits }),

  /** Auto mode: undo an applied proposal. The notice goes to the chat, like a review result. */
  revertProposal: (id: string) => request<{ proposal: Proposal; notice: string }>('POST', `/api/proposals/${encodeURIComponent(id)}/revert`),

  changes: (limit = 150) => request<ChangeEntry[]>('GET', `/api/changes?limit=${limit}`),
  /** Which kinds of entity changed since a household version; `all` means reload everything. */
  sync: (since: number) => request<{ version: number; entities: string[]; all: boolean }>('GET', `/api/sync?since=${since}`),
  undo: (seq: number) => request<void>('POST', `/api/changes/${seq}/undo`),

  saveSettings: (s: Settings) => request<Settings>('PUT', '/api/settings', s),
  timeZones: () => request<{ id: string; name: string }[]>('GET', '/api/time-zones'),
  notes: () => request<{ text: string }>('GET', '/api/notes'),
  saveNotes: (text: string) => request<void>('PUT', '/api/notes', { text }),

  /** The assistant, which runs on the server: queue a turn (null for an app note with no conversation to go to). */
  startTurn: (t: { text: string; notice: boolean; auto?: boolean; reviewNote?: string | null; accepted?: { summary: string; type: string; id?: string; outcome?: string }[]; files: { importId: number; text: string | null; unreadable: boolean }[] }) =>
    request<{ turnId: number; conversationId: number; ended?: boolean } | undefined>('POST', '/api/assistant/turns', t).then((r) => r ?? null),
  cancelTurn: (turnId: number) => request<void>('POST', `/api/assistant/turns/${turnId}/cancel`),
  currentConversation: () => request<{ conversationId: number | null; items: ChatItem[]; cost: number; runningTurnId: number | null; configured: boolean; showCost?: boolean }>('GET', '/api/assistant/conversations/current'),
  /** Ends the conversation by hand: the next message starts a fresh chat. */
  endConversation: () => request<void>('POST', '/api/assistant/conversations/current/end'),
  /** Removes the end-of-conversation divider, so the next message carries on the same chat. */
  continueConversation: (discard = false) => request<void>('POST', '/api/assistant/conversations/current/continue', { discard }),

  /**
   * Uploads one attachment: asks for an upload URL, PUTs the file straight to it (the file store; S3 in the cloud),
   * then completes. Returns the import's source_ref ("import:<id>").
   */
  async upload(blob: Blob, name: string): Promise<ImportInfo> {
    const target = await request<{ importId: number; url: string; method: string; headers: Record<string, string> }>(
      'POST', '/api/imports/upload-url', { name, size: blob.size });
    const res = await fetch(target.url, { method: target.method, headers: target.headers, body: blob, credentials: 'same-origin' });
    if (!res.ok) throw new ApiError(res.status, res.status === 413 ? 'That file is too large.' : `Upload failed (${res.status}).`);
    return request<ImportInfo>('POST', `/api/imports/${target.importId}/complete`);
  },
  importInfo: (id: number) => request<ImportInfo>('GET', `/api/imports/${id}/info`),
  /** A short-lived signed link to an attachment, usable in an <img> or a new tab. */
  importLink: (id: number) => request<{ url: string }>('GET', `/api/imports/${id}`).then((r) => r.url),
  /** A file the page must fetch itself (it needs the access token), as an object URL. */
  async blobUrl(path: string): Promise<string> {
    const res = await authedFetch(path);
    if (!res.ok) throw new ApiError(res.status, res.statusText);
    return URL.createObjectURL(await res.blob());
  },

  // ---- account and household
  account: () => request<{ userId: number; name: string; email?: string | null }>('GET', '/api/account'),
  sessions: () => request<{ id: string; device?: string | null; signedInAtUtc: string; lastUsedAtUtc: string; current: boolean }[]>('GET', '/api/account/sessions'),
  endSession: (id: string) => request<void>('DELETE', `/api/account/sessions/${id}`),
  people: () => request<{ people: { userId: number; name: string; role: string; lastSignIn?: string | null; memberId?: string | null }[]; activeInvites: number }>('GET', '/api/household/people'),
  pushSettings: () => request<PushSettings>('GET', '/api/push'),
  pushSubscribe: (s: { endpoint: string; p256dh: string; auth: string }) => request<PushSettings>('POST', '/api/push/subscriptions', s),
  pushUnsubscribe: (endpoint: string) => request<void>('POST', '/api/push/subscriptions/remove', { endpoint }),
  pushPrefs: (p: { morningAt: string | null; leaveMinutes: number | null }) => request<PushSettings>('PUT', '/api/push/prefs', p),
  pushTest: () => request<{ sent: number }>('POST', '/api/push/test'),
  // Calendar subscription link for the phone's Calendar app (the url only comes back when a link is made).
  calendarFeed: () => request<FeedLinks>('GET', '/api/account/calendar-feed'),
  makeCalendarFeed: (kind: FeedLinkKind) => request<{ status: FeedLinks; url: string }>('POST', `/api/account/calendar-feed?kind=${kind}`),
  removeCalendarFeed: () => request<FeedLinks>('POST', '/api/account/calendar-feed/remove'),
  linkMember: (memberId: string | null) => request<void>('PUT', '/api/account/member', { memberId }),
  createInvite: (role: 'adult' | 'viewer') => request<Invite>('POST', '/api/household/invites', { role }),
  households: () => request<HouseholdChoice[]>('GET', '/api/account/households'),
  leaveHousehold: () => request<{ householdId: number }>('DELETE', '/api/account/households/current'),
  joinHousehold: (code: string) => request<{ householdId: number; role: string }>('POST', '/api/account/households/join', { code }),
  revokeInvites: () => request<{ revoked: number }>('DELETE', '/api/household/invites'),
  /** Owner only: takes someone out of the household, or makes them an adult or view-only. */
  removePerson: (userId: number) => request<void>('DELETE', `/api/household/people/${userId}`),
  setPersonRole: (userId: number, role: 'adult' | 'viewer') => request<void>('PUT', `/api/household/people/${userId}/role`, { role }),
};

/** A new invite: the code is what someone types; the link (and its QR code) carries the same code. */
export interface Invite { url: string; code: string; role: 'adult' | 'viewer'; expiresAt: string }

/** This person's notifications in this household: null times mean off. `devices` counts every device they turned on. */
export interface PushSettings { publicKey: string; morningAt?: string | null; leaveMinutes?: number | null; memberId?: string | null; devices: number }

/** One of the households this account is in. */
export interface HouseholdChoice { householdId: number; name: string; role: 'owner' | 'adult' | 'viewer' }

/** An attached file. `status` "deleted" means the source is no longer kept. */
export interface ImportInfo { importId: number; name: string; contentType: string; sizeBytes: number; status: string; sourceRef: string }
