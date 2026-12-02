import type { ActivityView, ChatClient, ChatState } from '@yanki/core';
import { useEffect, useMemo, useSyncExternalStore } from 'react';
import { useChatClient } from './context.js';
import { sameView } from './timeline.js';

/** The Activity view's items, newest first (docs/m3-plan.md P19 (h)). */
export interface ActivitySnapshot {
  /** The first read finished. */
  readonly loaded: boolean;
  readonly items: readonly ActivityView[];
  /** The log may hold older items beyond what is read (`loadMore` reads them). */
  readonly hasMore: boolean;
}

export interface Activity extends ActivitySnapshot {
  readonly loadMore: () => void;
}

const PAGE = 50;
const NO_ITEMS: readonly ActivityView[] = Object.freeze([]);

/**
 * The feed behind {@link useActivity}, outside React. It reads the newest items of the engine's
 * Activity log (`ChatClient.activityViews`) and reads them again when the log changes
 * (`ChatState.activityVersion`) or when a conversation the items show changes its messages (an
 * item shows its message's current state: edited, deleted). An item keeps its object while its
 * message is unchanged, so a row re-renders only when what it shows changed. Nothing else of the
 * store is read: an item arriving re-renders the feed, not the timeline.
 */
export class ActivityFeed {
  private limit = PAGE;
  private items: readonly ActivityView[] = NO_ITEMS;
  private loaded = false;
  private signature = '';
  private snapshot: ActivitySnapshot = { loaded: false, items: NO_ITEMS, hasMore: false };
  private readonly listeners = new Set<() => void>();
  private unsubscribe: (() => void) | null = null;
  private running = false;
  private reading = false;
  private again = false;

  constructor(private readonly client: ChatClient) {}

  readonly getSnapshot = (): ActivitySnapshot => this.snapshot;

  readonly subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  };

  start(): void {
    if (this.running) return;
    this.running = true;
    this.unsubscribe = this.client.store.subscribe(() => {
      this.onStore();
    });
    this.signature = this.signatureOf(this.client.store.getState());
    void this.read();
  }

  stop(): void {
    this.running = false;
    this.unsubscribe?.();
    this.unsubscribe = null;
  }

  readonly loadMore = (): void => {
    if (!this.running || !this.snapshot.hasMore) return;
    this.limit += PAGE;
    void this.read();
  };

  /** What the shown items depend on: the log's version and their conversations' messages. */
  private signatureOf(state: ChatState): string {
    const shown = new Set(this.items.map((view) => view.item.conversationId));
    let signature = String(state.activityVersion);
    if (shown.size === 0) return signature;
    for (const conversation of state.conversations)
      if (shown.has(conversation.id))
        signature += `|${conversation.id}:${String(conversation.messagesVersion)}`;
    return signature;
  }

  private onStore(): void {
    const signature = this.signatureOf(this.client.store.getState());
    if (signature === this.signature) return;
    this.signature = signature;
    void this.read();
  }

  private async read(): Promise<void> {
    if (this.reading) {
      this.again = true;
      return;
    }
    this.reading = true;
    try {
      // Changes that came while a read ran are read once more after it.
      for (let first = true; first || this.takeAgain(); first = false) {
        const limit = this.limit;
        let views: ActivityView[];
        try {
          views = await this.client.activityViews({ limit });
        } catch {
          // A closed or failing store: what is shown stays; the next change reads again.
          return;
        }
        if (!this.running) return;
        this.items = reuseItems(this.items, views);
        this.loaded = true;
        this.signature = this.signatureOf(this.client.store.getState());
        this.publish(views.length >= limit);
      }
    } finally {
      this.reading = false;
    }
  }

  private takeAgain(): boolean {
    const again = this.again && this.running;
    this.again = false;
    return again;
  }

  private publish(hasMore: boolean): void {
    const previous = this.snapshot;
    if (
      previous.items === this.items &&
      previous.loaded === this.loaded &&
      previous.hasMore === hasMore
    )
      return;
    this.snapshot = { loaded: this.loaded, items: this.items, hasMore };
    for (const listener of [...this.listeners]) listener();
  }
}

function sameItem(a: ActivityView, b: ActivityView): boolean {
  if (a === b) return true;
  if (
    a.item.messageId !== b.item.messageId ||
    a.item.order !== b.item.order ||
    (a.item.unseen === true) !== (b.item.unseen === true)
  )
    return false;
  if (a.message === undefined || b.message === undefined) return a.message === b.message;
  return sameView(a.message, b.message);
}

function reuseItems(
  previous: readonly ActivityView[],
  next: readonly ActivityView[],
): readonly ActivityView[] {
  const byId = new Map(previous.map((view) => [view.item.messageId, view]));
  let changed = previous.length !== next.length;
  const items = next.map((view, index) => {
    const old = byId.get(view.item.messageId);
    const kept = old !== undefined && sameItem(old, view) ? old : view;
    if (kept !== previous[index]) changed = true;
    return kept;
  });
  return changed ? items : previous;
}

/**
 * The Activity view (docs/m3-plan.md P19 (h)): the engine's Activity items, newest first, each
 * with its message's current view while the message is held. Reads the next page on `loadMore`.
 */
export function useActivity(): Activity {
  const client = useChatClient();
  const feed = useMemo(() => new ActivityFeed(client), [client]);
  useEffect(() => {
    feed.start();
    return () => {
      feed.stop();
    };
  }, [feed]);
  const snapshot = useSyncExternalStore(feed.subscribe, feed.getSnapshot);
  return useMemo(() => ({ ...snapshot, loadMore: feed.loadMore }), [snapshot, feed]);
}
