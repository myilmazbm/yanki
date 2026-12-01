/**
 * Drafts of the writing field, one per conversation, kept across conversation switches and page
 * reloads in the browser's `localStorage` (one key for the signed-in user's drafts).
 *
 * A draft is message text, so it follows the local data rule (K11 (d), T13): it is deleted when
 * the user signs out and when the server revoked the session; it stays when the session merely
 * expired, for the same user; drafts of another user are never shown and are dropped when a
 * different user's field reads them. The data layer's store (`Storage.kv`, deleted with the local
 * database) would be the better home; no hook offers it to features yet (reported to the lead).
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

export class DraftStore {
  constructor(private readonly area: DraftArea | undefined = browserArea()) {}

  read(userId: string, conversationId: string): string {
    return this.load(userId)?.drafts[conversationId]?.text ?? '';
  }

  write(userId: string, conversationId: string, text: string, now: number): void {
    if (this.area === undefined) return;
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
 * Deletes the drafts when the user signs out (signed in → signed out without an end reason) or
 * the server revoked the session. Returns the function that stops watching.
 */
export function watchSession(
  store: DraftStore = drafts,
  session: {
    readonly subscribe: (listener: () => void) => () => void;
    readonly get: () => SessionState;
  } = { subscribe: subscribeSession, get: getSessionState },
): () => void {
  let previous = session.get().status;
  return session.subscribe(() => {
    const state = session.get();
    if (previous === 'signed-in' && state.status === 'signed-out' && state.ended !== 'expired')
      store.clear();
    previous = state.status;
  });
}
