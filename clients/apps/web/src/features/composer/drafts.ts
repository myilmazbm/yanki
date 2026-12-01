/**
 * Drafts of the writing field, one per conversation, kept across conversation switches and page
 * reloads in the browser's `localStorage` (one key for the signed-in user's drafts).
 *
 * A draft is message text, so it follows the local data rule (K11 (d), T13): it is deleted when
 * the user signs out and when the server revoked the session; it stays when the session merely
 * expired, for the same user; drafts of another user are never shown and are dropped when a
 * different user's field reads them. Nothing is written while no session is signed in: the field
 * that unmounts because the session just ended must not put back what the sign-out deleted. The
 * data layer's store (`Storage.kv`, deleted with the local database) would be the better home; no
 * hook offers it to features yet (reported to the lead).
 */
import { getSessionState, subscribeSession } from '../../platform/lifecycle.ts';
import type { SessionState } from '../../platform/lifecycle.ts';

const KEY = 'yanki.composer.drafts';
/** Older drafts are dropped beyond this many conversations (the least recently written first). */
const MAX_DRAFTS = 200;
/** A draft is written at most this often while the user types. */
export const DRAFT_SAVE_DELAY_MS = 400;

interface Saved {
  readonly userId: string;
  readonly drafts: Readonly<Record<string, { readonly text: string; readonly at: number }>>;
}

/** `localStorage` as this module needs it (tests pass a map). */
export interface DraftArea {
  getItem(key: string): string | null;
  setItem(key: string, value: string): void;
  removeItem(key: string): void;
}

function browserArea(): DraftArea | undefined {
  try {
    return window.localStorage;
  } catch {
    // Storage disabled by the browser's settings: drafts live only while the field is mounted.
    return undefined;
  }
}

function signedIn(): boolean {
  return getSessionState().status === 'signed-in';
}

export class DraftStore {
  constructor(
    private readonly area: DraftArea | undefined = browserArea(),
    /** Whether a session is signed in now; writes are dropped otherwise. */
    private readonly active: () => boolean = signedIn,
  ) {}

  read(userId: string, conversationId: string): string {
    return this.load(userId)?.drafts[conversationId]?.text ?? '';
  }

  write(userId: string, conversationId: string, text: string, now: number): void {
    if (this.area === undefined || !this.active()) return;
    const saved = this.load(userId);
    const others = Object.entries(saved?.drafts ?? {}).filter(([id]) => id !== conversationId);
    const all =
      text.trim() === '' ? others : [...others, [conversationId, { text, at: now }] as const];
    const kept = all.sort(([, a], [, b]) => b.at - a.at).slice(0, MAX_DRAFTS);
    try {
      if (kept.length === 0) this.area.removeItem(KEY);
      else this.area.setItem(KEY, JSON.stringify({ userId, drafts: Object.fromEntries(kept) }));
    } catch {
      // Quota exceeded: the draft stays in the field only.
    }
  }

  clear(): void {
    try {
      this.area?.removeItem(KEY);
    } catch {
      // Nothing to do: storage is not available.
    }
  }

  private load(userId: string): Saved | undefined {
    let raw: string | null;
    try {
      raw = this.area?.getItem(KEY) ?? null;
    } catch {
      return undefined;
    }
    if (raw === null) return undefined;
    let saved: Saved | undefined;
    try {
      saved = JSON.parse(raw) as Saved;
    } catch {
      saved = undefined;
    }
    if (saved?.userId !== userId || typeof saved.drafts !== 'object') {
      // Another user's drafts (or a damaged value) are never shown.
      this.clear();
      return undefined;
    }
    return saved;
  }
}

export const drafts = new DraftStore();

/**
 * Deletes the drafts whenever the app reaches a signed-out state that ends the local data (K11
 * (d), P18 (b)): the user signed out (signed in → signed out, no end reason, no session check),
 * the server revoked the session while it was used (`ended: 'revoked'`), or the session check at
 * page load says the presented session was revoked (`check.reason === 'revoked'`). An expired
 * session or a page that simply found no session keeps them for the same user. The state at the
 * time of the call is checked too. Returns the function that stops watching.
 */
export function watchSession(
  store: DraftStore = drafts,
  session: {
    readonly subscribe: (listener: () => void) => () => void;
    readonly get: () => SessionState;
  } = { subscribe: subscribeSession, get: getSessionState },
): () => void {
  let previous: SessionState['status'] = 'unknown';
  const check = (): void => {
    const state = session.get();
    if (state.status === 'signed-out' && endsLocalData(state, previous)) store.clear();
    previous = state.status;
  };
  check();
  return session.subscribe(check);
}

function endsLocalData(
  state: Extract<SessionState, { status: 'signed-out' }>,
  previous: SessionState['status'],
): boolean {
  if (state.ended === 'revoked') return true;
  if (state.ended !== undefined) return false;
  // The page-load answer of P18 (b): `SessionState.check` comes with m3-web-followups (read
  // structurally until this branch meets it; the lead may type it at merge).
  const { check } = state as { readonly check?: { readonly reason?: unknown } };
  if (check !== undefined) return check.reason === 'revoked';
  // No end reason and no check: the user's own sign-out.
  return previous === 'signed-in';
}
