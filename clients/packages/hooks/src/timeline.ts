import type { ChatClient, OutboxEntry, StoredMessage } from '@yanki/core';
import { useEffect, useMemo, useSyncExternalStore } from 'react';
import { useChatClient } from './context.js';
import { normalizeId, sameItems } from './equality.js';

/**
 * One row of a timeline, `seq` ascending, the sends not acknowledged yet last in send order.
 *
 * `key` is stable for the life of a row and is what a virtualized list keys rows by: an own
 * message keeps the key of its send (`c:<clientMsgId>`), so the row of a pending send turns into
 * the stored message in place when the `Ack` arrives, without a remount; any other message is
 * `m:<id>`. An entry object keeps its identity while its content is unchanged (same message
 * `rev`, same outbox state), so a memoized row re-renders only when its message changed.
 */
export type TimelineEntry =
  | {
      readonly kind: 'message';
      readonly key: string;
      readonly message: StoredMessage;
      /** Sent by the signed-in user. */
      readonly own: boolean;
    }
  | {
      /** A send not stored yet: `entry.state` is `pending` or `failed` (retry or discard it). */
      readonly kind: 'pending';
      readonly key: string;
      readonly entry: OutboxEntry;
    };

/**
 * The window of a conversation's timeline the screen renders.
 *
 * Contract for a virtualized list (react-virtuoso's `firstItemIndex`, docs/spike-c-message-list.md):
 * `entries[i]` has the absolute index `firstItemIndex + i`. Loading older messages prepends
 * entries and lowers `firstItemIndex` by exactly the number prepended, so the rows already shown
 * keep their absolute index and the list does not jump. New messages and pending sends append at
 * the end. The window never drops rows at the top while it lives (deleted messages stay as
 * tombstones, `message.deletedAt`); it starts again only for another conversation.
 */
export interface TimelineSnapshot {
  readonly conversationId: string;
  readonly entries: readonly TimelineEntry[];
  readonly firstItemIndex: number;
  /** The first local read finished; before it `entries` is empty for lack of reading. */
  readonly loaded: boolean;
  /** Older messages may exist (locally or on the server); `loadOlder` fetches them. */
  readonly hasOlder: boolean;
  readonly loadingOlder: boolean;
  /** The last `loadOlder` could not reach the server; calling it again retries. */
  readonly olderFailed: boolean;
}

export interface Timeline extends TimelineSnapshot {
  /** Prepend the next older page: from the device first, then from the server. */
  loadOlder(): void;
  /**
   * The user saw the message with this `seq` (it was on screen while the page was readable). The
   * highest seen `seq` moves the read cursor (`ChatClient.markRead`, at most once a second); while
   * the timeline is not readable it is held and sent once it is.
   */
  markSeen(seq: bigint): void;
}

export interface TimelineOptions {
  /** Messages per page read (device and server). Default 50. */
  pageSize?: number;
  /**
   * The user can read the timeline now (the page is visible and focused, the app decides).
   * Default `true`. While `false`, {@link Timeline.markSeen} does not move the read cursor.
   */
  readable?: boolean;
}

/** Room below the first absolute index for every prepend a window can see. */
export const TIMELINE_BASE_INDEX = 1_000_000_000;
const DEFAULT_PAGE_SIZE = 50;
/** Page size of the re-read of a window that grew large. */
const REREAD_PAGE = 500;

const EMPTY_ENTRIES: readonly TimelineEntry[] = Object.freeze([]);

/**
 * The window behind {@link useTimeline}, outside React. It reads the stored messages of one
 * conversation through `ChatClient.listMessages` (the M2 surface) and re-reads the window when
 * the conversation's `messagesVersion` grows; the pending sends come from
 * `ConversationView.outbox`. Reads run one at a time, in order.
 */
export class TimelineWindow {
  private messages: readonly StoredMessage[] = [];
  /** `seq` of the lowest message of the first non-empty read: index `TIMELINE_BASE_INDEX`. */
  private anchor: bigint | undefined;
  private outbox: readonly OutboxEntry[] = [];
  /** Pending sends shown until a read confirms they were stored (no flicker on the Ack). */
  private keptPending: readonly OutboxEntry[] = [];
  private version = -1;
  private hasOlder = true;
  private loadingOlder = false;
  private olderFailed = false;
  private loaded = false;
  private snapshot: TimelineSnapshot;
  private readonly entryCache = new Map<string, TimelineEntry>();
  private readonly listeners = new Set<() => void>();
  private chain: Promise<void> = Promise.resolve();
  private refreshQueued = false;
  private generation = 0;
  private running = false;
  private unsubscribe: (() => void) | null = null;
  private readable = true;
  private seen = -1n;

  constructor(
    private readonly client: ChatClient,
    readonly conversationId: string,
    private readonly pageSize: number = DEFAULT_PAGE_SIZE,
  ) {
    this.snapshot = {
      conversationId,
      entries: EMPTY_ENTRIES,
      firstItemIndex: TIMELINE_BASE_INDEX,
      loaded: false,
      hasOlder: true,
      loadingOlder: false,
      olderFailed: false,
    };
  }

  readonly getSnapshot = (): TimelineSnapshot => this.snapshot;

  readonly subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  };

  /** Starts following the store (again after {@link TimelineWindow.stop}). */
  start(): void {
    if (this.running) return;
    this.running = true;
    this.generation += 1;
    // Work queued for the previous run is skipped by the new generation: nothing of it is pending.
    this.refreshQueued = false;
    this.loadingOlder = false;
    this.unsubscribe = this.client.store.subscribe(() => {
      this.onStore();
    });
    const view = this.client.store.conversation(this.conversationId);
    this.outbox = view?.outbox ?? [];
    this.version = view?.messagesVersion ?? -1;
    if (this.loaded) this.queueRefresh();
    else this.enqueue((generation) => this.initial(generation));
  }

  stop(): void {
    this.running = false;
    this.generation += 1;
    this.unsubscribe?.();
    this.unsubscribe = null;
  }

  readonly loadOlder = (): void => {
    if (!this.running || this.loadingOlder || !this.hasOlder) return;
    this.loadingOlder = true;
    this.publish();
    this.enqueue((generation) => this.older(generation));
  };

  readonly markSeen = (seq: bigint): void => {
    if (seq > this.seen) this.seen = seq;
    this.flushSeen();
  };

  setReadable(readable: boolean): void {
    this.readable = readable;
    this.flushSeen();
  }

  private flushSeen(): void {
    if (!this.running || !this.readable || this.seen < 0n) return;
    const view = this.client.store.conversation(this.conversationId);
    if (view !== undefined && this.seen <= view.lastReadSeq) return;
    this.client.markRead(this.conversationId, this.seen);
  }

  private onStore(): void {
    const view = this.client.store.conversation(this.conversationId);
    if (view === undefined) return;
    if (!sameItems(view.outbox, this.outbox)) {
      // Keep the sends that left the outbox until the re-read shows them stored.
      const next = new Set(view.outbox.map((entry) => entry.clientMsgId));
      this.keptPending = [
        ...this.keptPending,
        ...this.outbox.filter((entry) => !next.has(entry.clientMsgId)),
      ];
      this.outbox = view.outbox;
      this.rebuild();
      this.queueRefresh();
    }
    if (view.messagesVersion !== this.version) {
      this.version = view.messagesVersion;
      this.queueRefresh();
    }
    this.flushSeen();
  }

  private enqueue(run: (generation: number) => Promise<void>): void {
    const generation = this.generation;
    this.chain = this.chain
      .then(() => (generation === this.generation ? run(generation) : undefined))
      .catch(() => {
        // A failed local read leaves the window as it was; the next change reads again.
      });
  }

  private queueRefresh(): void {
    if (this.refreshQueued) return;
    this.refreshQueued = true;
    this.enqueue(async (generation) => {
      this.refreshQueued = false;
      await this.refresh(generation);
    });
  }

  private async initial(generation: number): Promise<void> {
    const newest = await this.client.listMessages(this.conversationId, { limit: this.pageSize });
    if (generation !== this.generation) return;
    this.replace(newest);
    this.loaded = true;
    this.rebuild();
    // Less than a page on the device: the server may hold more (a conversation opened for the
    // first time on this device holds nothing yet).
    if (newest.length < this.pageSize) {
      this.loadingOlder = true;
      this.publish();
      await this.older(generation);
    }
  }

  private async refresh(generation: number): Promise<void> {
    const first = this.messages[0];
    if (first === undefined) {
      const newest = await this.client.listMessages(this.conversationId, {
        limit: this.pageSize,
      });
      if (generation !== this.generation) return;
      this.replace(newest);
    } else {
      // The whole window again: an edit or a delete anywhere in it changes a message's rev.
      const read: StoredMessage[] = [];
      let after = first.seq - 1n;
      for (;;) {
        const page = await this.client.listMessages(this.conversationId, {
          afterSeq: after,
          limit: REREAD_PAGE,
        });
        if (generation !== this.generation) return;
        read.push(...page);
        const last = page[page.length - 1];
        if (page.length < REREAD_PAGE || last === undefined) break;
        after = last.seq;
      }
      this.replace(read);
    }
    this.keptPending = [];
    this.loaded = true;
    this.rebuild();
  }

  private async older(generation: number): Promise<void> {
    try {
      const low = this.messages[0]?.seq;
      let page =
        low === undefined
          ? []
          : await this.client.listMessages(this.conversationId, {
              beforeSeq: low,
              limit: this.pageSize,
            });
      if (generation !== this.generation) return;
      let hasOlder = page.length === this.pageSize;
      if (!hasOlder) {
        try {
          hasOlder = await this.client.loadOlder(this.conversationId, this.pageSize);
          this.olderFailed = false;
        } catch {
          // Offline or the server refused: what the device holds is shown; a later call retries.
          hasOlder = true;
          this.olderFailed = true;
        }
        if (generation !== this.generation) return;
        page = await this.client.listMessages(
          this.conversationId,
          low === undefined ? { limit: this.pageSize } : { beforeSeq: low, limit: this.pageSize },
        );
        if (generation !== this.generation) return;
        // The server answered more than one page below the device's window: there is more.
        if (page.length === this.pageSize) hasOlder = true;
      }
      this.replace(low === undefined ? page : [...page, ...this.messages]);
      this.hasOlder = hasOlder;
    } finally {
      if (generation === this.generation) {
        this.loadingOlder = false;
        this.rebuild();
      }
    }
  }

  /** Takes a new window, reusing the message objects whose state did not change. */
  private replace(next: readonly StoredMessage[]): void {
    const previous = new Map(this.messages.map((message) => [message.id, message]));
    this.messages = next.map((message) => {
      const old = previous.get(message.id);
      return old?.rev === message.rev && old.seq === message.seq ? old : message;
    });
    if (this.anchor === undefined && this.messages[0] !== undefined) {
      this.anchor = this.messages[0].seq;
      // A window that starts at its first read has not looked below it yet.
      this.hasOlder = true;
    }
  }

  private entryFor(entry: TimelineEntry): TimelineEntry {
    const cached = this.entryCache.get(entry.key);
    if (cached?.kind === entry.kind) {
      if (cached.kind === 'message' && entry.kind === 'message' && cached.message === entry.message)
        return cached;
      if (cached.kind === 'pending' && entry.kind === 'pending' && cached.entry === entry.entry)
        return cached;
    }
    this.entryCache.set(entry.key, entry);
    return entry;
  }

  private rebuild(): void {
    const self = this.client.store.getState().userId;
    const entries: TimelineEntry[] = [];
    const stored = new Set<string>();
    for (const message of this.messages) {
      const own = message.senderId === self;
      if (own) stored.add(message.clientMsgId);
      entries.push(
        this.entryFor({
          kind: 'message',
          key: own ? `c:${message.clientMsgId}` : `m:${message.id}`,
          message,
          own,
        }),
      );
    }
    const pending = [...this.keptPending, ...this.outbox].sort((a, b) => a.order - b.order);
    const shown = new Set<string>();
    for (const entry of pending) {
      if (stored.has(entry.clientMsgId) || shown.has(entry.clientMsgId)) continue;
      shown.add(entry.clientMsgId);
      entries.push(this.entryFor({ kind: 'pending', key: `c:${entry.clientMsgId}`, entry }));
    }
    const live = new Set(entries.map((entry) => entry.key));
    for (const key of [...this.entryCache.keys()]) {
      if (!live.has(key)) this.entryCache.delete(key);
    }
    let below = 0;
    if (this.anchor !== undefined) {
      for (const message of this.messages) {
        if (message.seq >= this.anchor) break;
        below += 1;
      }
    }
    const firstItemIndex = TIMELINE_BASE_INDEX - below;
    const previous = this.snapshot;
    this.snapshot = {
      conversationId: this.conversationId,
      entries: sameItems(entries, previous.entries) ? previous.entries : entries,
      firstItemIndex,
      loaded: this.loaded,
      hasOlder: this.hasOlder,
      loadingOlder: this.loadingOlder,
      olderFailed: this.olderFailed,
    };
    if (
      this.snapshot.entries !== previous.entries ||
      firstItemIndex !== previous.firstItemIndex ||
      this.loaded !== previous.loaded ||
      this.hasOlder !== previous.hasOlder ||
      this.loadingOlder !== previous.loadingOlder ||
      this.olderFailed !== previous.olderFailed
    ) {
      this.notify();
    } else {
      this.snapshot = previous;
    }
  }

  private publish(): void {
    this.rebuild();
  }

  private notify(): void {
    for (const listener of [...this.listeners]) listener();
  }
}

/**
 * The timeline window of one conversation (see {@link TimelineSnapshot} for the contract a
 * virtualized list relies on). Another conversation id starts a new window.
 */
export function useTimeline(conversationId: string, options: TimelineOptions = {}): Timeline {
  const client = useChatClient();
  const id = normalizeId(conversationId);
  const pageSize = options.pageSize ?? DEFAULT_PAGE_SIZE;
  const readable = options.readable ?? true;
  const timeline = useMemo(() => new TimelineWindow(client, id, pageSize), [client, id, pageSize]);
  useEffect(() => {
    timeline.start();
    return () => {
      timeline.stop();
    };
  }, [timeline]);
  useEffect(() => {
    timeline.setReadable(readable);
  }, [timeline, readable]);
  const snapshot = useSyncExternalStore(timeline.subscribe, timeline.getSnapshot);
  return useMemo(
    () => ({ ...snapshot, loadOlder: timeline.loadOlder, markSeen: timeline.markSeen }),
    [snapshot, timeline],
  );
}
