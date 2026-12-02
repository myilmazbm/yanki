import type { ChatClient, ChatStore, OutboxEntry } from '@yanki/core';
import { sameItems } from './equality.js';

/**
 * What a kept window was read at: its conversation's `messagesVersion` and outbox when it was
 * stopped. The window shows exactly the store at that point.
 */
export interface KeptStamp {
  readonly version: number;
  readonly outbox: readonly OutboxEntry[];
}

interface Kept<T> {
  readonly conversationId: string;
  readonly value: T;
  readonly stamp: KeptStamp;
}

/** How many timeline windows a client keeps (plan-v1 section 6: "an LRU of 50 timelines"). */
export const KEPT_TIMELINES = 50;

/**
 * The timeline windows of the conversations opened last, per client, so that going back to one
 * shows its rows in the first commit (plan-v1 section 6, "channel switch from memory"). A window
 * is kept only while its conversation is unchanged: one listener on the store (held only while
 * something is kept) drops the window of a conversation whose messages or outbox changed, that
 * left the store (left, deleted, a reset) or whose client now belongs to another user. A kept
 * window itself holds no subscription and does no work; a value is handed out once (`take`).
 */
export class KeptTimelines<T> {
  /** Insertion order is the use order: the first entry is the least recently kept. */
  private readonly entries = new Map<string, Kept<T>>();
  private unsubscribe: (() => void) | null = null;
  private userId: string | null = null;

  constructor(
    private readonly store: ChatStore,
    readonly limit: number = KEPT_TIMELINES,
  ) {}

  get size(): number {
    return this.entries.size;
  }

  /**
   * Keeps `value` under `key` (the newest), unless the store already moved past `stamp`; drops
   * the least recently kept one beyond the bound.
   */
  put(key: string, conversationId: string, value: T, stamp: KeptStamp): void {
    this.entries.delete(key);
    const userId = this.store.getState().userId;
    if (userId !== this.userId) {
      this.entries.clear();
      this.userId = userId;
    }
    if (userId === null || !this.unchanged(conversationId, stamp)) {
      this.release();
      return;
    }
    this.entries.set(key, { conversationId, value, stamp });
    for (const oldest of this.entries.keys()) {
      if (this.entries.size <= this.limit) break;
      this.entries.delete(oldest);
    }
    this.unsubscribe ??= this.store.subscribe(this.onStore);
  }

  /** Hands out the value kept under `key` (it is no longer kept) if its conversation is unchanged. */
  take(key: string): T | undefined {
    const kept = this.entries.get(key);
    if (kept === undefined) return undefined;
    this.entries.delete(key);
    const valid =
      this.store.getState().userId === this.userId &&
      this.unchanged(kept.conversationId, kept.stamp);
    this.release();
    return valid ? kept.value : undefined;
  }

  /** Stops keeping `value` under `key` (it is in use again). */
  drop(key: string, value: T): void {
    if (this.entries.get(key)?.value !== value) return;
    this.entries.delete(key);
    this.release();
  }

  private unchanged(conversationId: string, stamp: KeptStamp): boolean {
    const view = this.store.conversation(conversationId);
    return view?.messagesVersion === stamp.version && sameItems(view.outbox, stamp.outbox);
  }

  private readonly onStore = (): void => {
    if (this.store.getState().userId !== this.userId) {
      this.entries.clear();
    } else {
      for (const [key, kept] of this.entries)
        if (!this.unchanged(kept.conversationId, kept.stamp)) this.entries.delete(key);
    }
    this.release();
  };

  /** Nothing kept: the store listener goes. */
  private release(): void {
    if (this.entries.size > 0 || this.unsubscribe === null) return;
    this.unsubscribe();
    this.unsubscribe = null;
  }
}

const caches = new WeakMap<ChatClient, KeptTimelines<unknown>>();

/** The kept windows of `client` (they go with it: a new client starts with none). */
export function keptTimelinesOf<T>(client: ChatClient): KeptTimelines<T> {
  let cache = caches.get(client);
  if (cache === undefined) {
    cache = new KeptTimelines<unknown>(client.store);
    caches.set(client, cache);
  }
  return cache as KeptTimelines<T>;
}
