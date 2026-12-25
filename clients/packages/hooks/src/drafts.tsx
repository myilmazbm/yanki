import { systemTimerHost } from '@yanki/core';
import type { KvStore, TimerHandle, TimerHost } from '@yanki/core';
import { createContext, use } from 'react';
import type { ReactNode } from 'react';

/** The key of the drafts in the user's local store (`Storage.kv`). */
export const DRAFTS_KEY = 'yanki.drafts';

export interface DraftStoreOptions {
  /** The signed-in user's local store: deleted with the local data, so the drafts go with it. */
  kv: Pick<KvStore, 'get' | 'set' | 'delete'>;
  timers?: TimerHost;
  /** The drafts are written this long after the last change. Default 400 ms. */
  saveDelayMs?: number;
  /** Drafts kept (the least recently written go first). Default 200. */
  maxDrafts?: number;
}

interface Draft {
  readonly text: string;
  readonly at: number;
}

/**
 * The writing field's drafts, one per conversation (K11 (d), T13). They are message text, so they
 * live in the signed-in user's own local store (`Storage.kv`, in the user's database): every way
 * the local data is deleted (sign-out, a revoked session, also one found at page load, another
 * user signing in) deletes them, and no other user's field ever reads them. They are read once
 * when the session's engine starts ({@link DraftStore.load}); reading and changing a draft is then
 * a memory access, and the store is written shortly after the last change. After
 * {@link DraftStore.close} (the engine stops) nothing is written any more.
 */
export class DraftStore {
  private readonly drafts = new Map<string, Draft>();
  private readonly timers: TimerHost;
  private readonly saveDelayMs: number;
  private readonly maxDrafts: number;
  private timer: { readonly handle: TimerHandle } | null = null;
  private dirty = false;
  private closed = false;
  private writing: Promise<void> = Promise.resolve();

  constructor(private readonly options: DraftStoreOptions) {
    this.timers = options.timers ?? systemTimerHost;
    this.saveDelayMs = options.saveDelayMs ?? 400;
    this.maxDrafts = options.maxDrafts ?? 200;
  }

  /** Reads the drafts from the store; a damaged or missing value is no drafts. */
  async load(): Promise<void> {
    let text: string | undefined;
    try {
      text = await this.options.kv.get(DRAFTS_KEY);
    } catch {
      return;
    }
    if (text === undefined) return;
    this.absorb(text);
  }

  /**
   * Replaces the drafts with `text`, a {@link DraftStore.snapshot} taken when the page this one
   * replaces went (it is newer than the store, whose write may not have finished), and writes them.
   */
  restore(text: string): void {
    if (this.closed) return;
    try {
      const parsed: unknown = JSON.parse(text);
      if (typeof parsed !== 'object' || parsed === null) return;
    } catch {
      return; // A damaged copy: the store's drafts stay.
    }
    this.drafts.clear();
    this.absorb(text);
    this.dirty = true;
    void this.flush();
  }

  /** The drafts as the store holds them once written, synchronously (the page is going). */
  snapshot(): string {
    return JSON.stringify(Object.fromEntries(this.kept()));
  }

  private kept(): [string, Draft][] {
    return [...this.drafts.entries()].sort(([, a], [, b]) => b.at - a.at).slice(0, this.maxDrafts);
  }

  private absorb(text: string): void {
    try {
      const parsed: unknown = JSON.parse(text);
      if (typeof parsed !== 'object' || parsed === null) return;
      for (const [id, value] of Object.entries(parsed as Record<string, unknown>)) {
        const draft = value as Partial<Draft> | null;
        if (typeof draft?.text === 'string' && typeof draft.at === 'number') {
          this.drafts.set(id, { text: draft.text, at: draft.at });
        }
      }
    } catch {
      // A damaged value: no drafts.
    }
  }

  /** The draft of a conversation (`''` without one). */
  get(conversationId: string): string {
    return this.drafts.get(conversationId)?.text ?? '';
  }

  /** The keys of the drafts held that start with `prefix`. */
  keys(prefix: string): string[] {
    return [...this.drafts.keys()].filter((key) => key.startsWith(prefix));
  }

  /** Changes a conversation's draft; blank text removes it. Ignored once closed. */
  set(conversationId: string, text: string): void {
    if (this.closed) return;
    const current = this.drafts.get(conversationId);
    if (text.trim() === '') {
      if (current === undefined) return;
      this.drafts.delete(conversationId);
    } else {
      if (current?.text === text) return;
      this.drafts.set(conversationId, { text, at: this.timers.now() });
    }
    this.dirty = true;
    if (this.timer !== null) this.timers.clearTimeout(this.timer.handle);
    this.timer = {
      handle: this.timers.setTimeout(() => {
        this.timer = null;
        void this.flush();
      }, this.saveDelayMs),
    };
  }

  /** Writes pending changes now. Never rejects (a failed write keeps the drafts in memory). */
  flush(): Promise<void> {
    if (this.timer !== null) {
      this.timers.clearTimeout(this.timer.handle);
      this.timer = null;
    }
    if (!this.dirty || this.closed) return this.writing;
    this.dirty = false;
    const kept = this.kept();
    const { kv } = this.options;
    this.writing = this.writing
      .then(() =>
        kept.length === 0
          ? kv.delete(DRAFTS_KEY)
          : kv.set(DRAFTS_KEY, JSON.stringify(Object.fromEntries(kept))),
      )
      .catch(() => {
        // The store refused (quota, closing): the drafts stay in memory for this session.
      });
    return this.writing;
  }

  /** Writes what is pending, then ignores every later change (the engine is stopping). */
  async close(): Promise<void> {
    await this.flush();
    this.closed = true;
  }
}

const DraftContext = createContext<DraftStore | null>(null);

/** Makes the session's drafts available to the writing fields below it. */
export function DraftProvider({
  drafts,
  children,
}: {
  readonly drafts: DraftStore;
  readonly children: ReactNode;
}) {
  return <DraftContext value={drafts}>{children}</DraftContext>;
}

/** The session's drafts; `null` outside a {@link DraftProvider} (no draft is kept then). */
export function useDrafts(): DraftStore | null {
  return use(DraftContext);
}
