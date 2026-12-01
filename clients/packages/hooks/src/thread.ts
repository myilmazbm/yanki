import { FEATURE_LEVEL_M3, isYankiApiError, isYankiFeatureLevelError } from '@yanki/core';
import type { ChatClient, MessageView, OutboxEntry } from '@yanki/core';
import { useEffect, useMemo, useSyncExternalStore } from 'react';
import { useChatClient } from './context.js';
import { normalizeId, sameItems } from './equality.js';
import { sameView } from './timeline.js';
import type { TimelineEntry } from './timeline.js';

/**
 * Where the thread's root stands: `loading` (not held, its page is on its way), `shown` (held:
 * `Thread.root`, a deleted root included), `hidden` (below the user's visibility while some of its
 * replies are visible: show a placeholder in its place, "Thread (T1)") or `missing` (no such root
 * in this conversation, or no reply visible to the user).
 */
export type ThreadRootState = 'loading' | 'shown' | 'hidden' | 'missing';

/**
 * A thread as the panel shows it ("Thread (T1)"): the root and the window of its newest replies
 * held on the device, with the replies of the user not stored yet (pending or failed) last. Entries
 * follow the timeline's contract ({@link TimelineEntry}: stable keys, an own reply keeps the key of
 * its send, an entry keeps its object while its message is unchanged).
 */
export interface ThreadSnapshot {
  readonly conversationId: string;
  readonly rootId: string;
  /** The first read of the device finished. */
  readonly loaded: boolean;
  readonly rootState: ThreadRootState;
  readonly root?: MessageView;
  readonly entries: readonly TimelineEntry[];
  /** Older replies exist beyond the window (on the device or on the server). */
  readonly hasOlder: boolean;
  /** A thread page is being read (the newest page or an older one). */
  readonly loading: boolean;
  /** The last page read failed (offline, a busy server); `retry` reads it again. */
  readonly failed: boolean;
}

export interface Thread extends ThreadSnapshot {
  /** Widen the window by a page: from the device first, then the thread's older page. */
  readonly loadOlder: () => void;
  /** Read again the page whose read failed. */
  readonly retry: () => void;
}

/** Replies per page (the device window grows by it; the server's page is the same size). */
const PAGE = 50;
const EMPTY_ENTRIES: readonly TimelineEntry[] = Object.freeze([]);

/**
 * The window behind {@link useThread}, outside React. It reads the root (`messageView`) and the
 * newest replies held on the device (`threadViews`) and reads them again whenever the
 * conversation's `messagesVersion` grows. It reads the thread page from the server
 * (`ChatClient.loadThread`, which stores what the page carries and moves no watermark) when the
 * device cannot show the thread as the summary describes it: the root is not held, the derived
 * summary is stale (`MessageView.threadStale`: replies may have arrived the device never got), or
 * the window holds fewer replies than the summary counts. One read per state of the summary: a
 * thread whose count cannot be reached (replies below the user's visibility) is not read again
 * until the summary changes. It never moves the read cursor ("Thread (T1)": the thread panel sends
 * no `MarkRead`).
 */
export class ThreadWindow {
  private limit = PAGE;
  private root: MessageView | undefined;
  private replies: readonly MessageView[] = [];
  private outbox: readonly OutboxEntry[] = [];
  /** Own replies that left the outbox, shown until a read finds them stored (no flicker). */
  private kept: readonly OutboxEntry[] = [];
  private version = -1;
  private loaded = false;
  private rootVisible: boolean | undefined;
  private missing = false;
  private loading = false;
  private failed = false;
  /** The server said there is nothing older than the lowest reply it gave. */
  private exhausted = false;
  /** The summary the last newest-page read was made for (one read per state). */
  private readFor: string | null = null;
  /**
   * A newest page was just read: the summary state the device shows next is what that page left
   * (a root below the history frontier gets a summary marked stale by it), not a reason to read
   * again. The next check adopts it as {@link readFor}.
   */
  private adoptNext = false;
  private failedRead: (() => void) | null = null;
  /** The failed read ran while not connected: it is made again when the connection opens. */
  private retryOnOpen = false;
  private open = false;
  private running = false;
  private generation = 0;
  private chain: Promise<void> = Promise.resolve();
  private readQueued = false;
  /** The effective feature level was at least 3 at the last store change. */
  private level = false;
  private unsubscribe: (() => void) | null = null;
  private readonly listeners = new Set<() => void>();
  private readonly entryCache = new Map<string, TimelineEntry>();
  private snapshot: ThreadSnapshot;

  constructor(
    private readonly client: ChatClient,
    readonly conversationId: string,
    readonly rootId: string,
  ) {
    this.snapshot = {
      conversationId,
      rootId,
      loaded: false,
      rootState: 'loading',
      entries: EMPTY_ENTRIES,
      hasOlder: false,
      loading: false,
      failed: false,
    };
  }

  readonly getSnapshot = (): ThreadSnapshot => this.snapshot;

  readonly subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  };

  start(): void {
    if (this.running) return;
    this.running = true;
    this.generation += 1;
    this.unsubscribe = this.client.store.subscribe(() => {
      this.onStore();
    });
    const view = this.client.store.conversation(this.conversationId);
    this.outbox = this.repliesOf(view?.outbox);
    this.version = view?.messagesVersion ?? -1;
    this.level = this.m3();
    this.open = this.client.store.getState().connection === 'open';
    this.queueRead();
  }

  /**
   * The thread page is an M3 route: below the effective level 3 (no level known yet on this device,
   * or a node announced a lower one) it is not read and nothing is shown as failed; the read waits
   * for the level to rise. At a level remembered from an earlier session it is read at once; while
   * offline that read fails like any other and is made again when the connection opens.
   */
  private m3(): boolean {
    return this.client.store.getState().featureLevel >= FEATURE_LEVEL_M3;
  }

  stop(): void {
    this.running = false;
    this.generation += 1;
    this.unsubscribe?.();
    this.unsubscribe = null;
  }

  readonly loadOlder = (): void => {
    if (!this.running || this.loading) return;
    this.limit += PAGE;
    const generation = this.generation;
    this.enqueue(async () => {
      await this.readDevice(generation);
      // The device holds fewer than the window now asks for: the thread's older page.
      if (this.replies.length < this.limit && this.olderOnServer()) {
        const lowest = this.replies[0]?.seq;
        await this.readPage(generation, lowest === undefined ? {} : { beforeSeq: lowest });
      }
    });
  };

  readonly retry = (): void => {
    const again = this.failedRead;
    if (!this.running || again === null) return;
    again();
  };

  private repliesOf(outbox: readonly OutboxEntry[] | undefined): readonly OutboxEntry[] {
    const mine = (outbox ?? []).filter((entry) => entry.parentId === this.rootId);
    return sameItems(mine, this.outbox) ? this.outbox : mine;
  }

  private onStore(): void {
    const open = this.client.store.getState().connection === 'open';
    if (open !== this.open) {
      this.open = open;
      if (open && this.retryOnOpen) {
        this.retryOnOpen = false;
        this.retry();
      }
    }
    const level = this.m3();
    if (level !== this.level) {
      this.level = level;
      // The level reached 3 (the first Welcome after a reload): the read that waited is made now.
      if (level) this.queueRead();
    }
    const view = this.client.store.conversation(this.conversationId);
    if (view === undefined) return;
    const outbox = this.repliesOf(view.outbox);
    if (outbox !== this.outbox) {
      const next = new Set(outbox.map((entry) => entry.clientMsgId));
      // Only a send still on its way can be stored next; a failed one that left was discarded by
      // the user and is never stored, so it is dropped at once.
      this.kept = [
        ...this.kept,
        ...this.outbox.filter((entry) => entry.state === 'pending' && !next.has(entry.clientMsgId)),
      ];
      this.outbox = outbox;
      this.rebuild();
      this.queueRead();
    }
    if (view.messagesVersion !== this.version) {
      this.version = view.messagesVersion;
      this.queueRead();
    }
  }

  private enqueue(run: () => Promise<void>): void {
    this.chain = this.chain.then(run).catch(() => {
      // A failed local read leaves the panel as it was; the next change reads again.
    });
  }

  private queueRead(): void {
    if (this.readQueued) return;
    this.readQueued = true;
    const generation = this.generation;
    this.enqueue(async () => {
      this.readQueued = false;
      await this.readDevice(generation);
      await this.maybeReadNewest(generation);
    });
  }

  private async readDevice(generation: number): Promise<void> {
    if (generation !== this.generation) return;
    const [root, replies] = await Promise.all([
      this.client.messageView(this.conversationId, { messageId: this.rootId }),
      this.client.threadViews(this.conversationId, this.rootId, { limit: this.limit }),
    ]);
    if (generation !== this.generation) return;
    this.root = root?.stored === undefined ? undefined : reuse(this.root, root);
    this.replies = reuseAll(this.replies, replies);
    this.loaded = true;
    const stored = new Set(replies.map((view) => view.clientMsgId));
    this.kept = this.kept.filter((entry) => !stored.has(entry.clientMsgId));
    this.rebuild();
  }

  /** The newest page, when the device cannot show the thread as its summary says. */
  private async maybeReadNewest(generation: number): Promise<void> {
    if (generation !== this.generation || this.loading || !this.m3()) return;
    const root = this.root;
    const summary = root?.thread;
    const counted = summary?.replyCount ?? 0;
    const need =
      root === undefined
        ? this.rootVisible === undefined && !this.missing
        : summary === undefined ||
          root.threadStale === true ||
          this.replies.length < Math.min(counted, this.limit);
    const state = `${String(summary?.lastReplySeq ?? -1n)}:${String(counted)}:${String(root?.threadStale === true)}:${String(root === undefined)}`;
    if (this.adoptNext) {
      this.adoptNext = false;
      this.readFor = state;
      return;
    }
    if (!need) return;
    if (state === this.readFor) return;
    this.readFor = state;
    await this.readPage(generation, {});
  }

  private olderOnServer(): boolean {
    if (this.exhausted) return false;
    const counted = this.root?.thread?.replyCount;
    // Without a summary (a hidden root) only the server knows: ask it.
    return counted === undefined || counted > this.replies.length;
  }

  private async readPage(generation: number, query: { beforeSeq?: bigint }): Promise<void> {
    if (generation !== this.generation) return;
    this.loading = true;
    this.failed = false;
    this.failedRead = null;
    this.retryOnOpen = false;
    this.rebuild();
    try {
      const page = await this.client.loadThread(this.conversationId, this.rootId, {
        ...query,
        limit: PAGE,
      });
      if (generation !== this.generation) return;
      this.rootVisible = page.rootVisible;
      if (!page.hasMore) this.exhausted = true;
      if (query.beforeSeq === undefined) {
        // The device is read again next (queued below, or already queued by the page's own
        // store change): what it shows then is this page's result.
        this.adoptNext = true;
        this.queueRead();
      }
    } catch (error) {
      if (generation !== this.generation) return;
      if (isYankiApiError(error) && error.status === 404) {
        this.missing = true;
      } else if (isYankiFeatureLevelError(error)) {
        // The level fell below 3 while the read was queued: not a failure. The newest page is
        // read again when the level rises (the summary's state is forgotten).
        this.readFor = null;
      } else {
        // Offline or a busy server: shown, retried by the user (or by the next change of the
        // summary).
        this.failed = true;
        this.failedRead = () => {
          this.enqueue(() => this.readPage(this.generation, query));
        };
        this.retryOnOpen = this.client.store.getState().connection !== 'open';
      }
    } finally {
      if (generation === this.generation) {
        this.loading = false;
        this.rebuild();
      }
    }
    // What the page stored arrives as a new messages version: the device is read again then.
  }

  private rootState(): ThreadRootState {
    if (this.root !== undefined) return 'shown';
    if (this.missing) return 'missing';
    if (this.rootVisible === false) return 'hidden';
    return 'loading';
  }

  private selfId(): string | null {
    return this.client.store.getState().userId;
  }

  private entryFor(entry: TimelineEntry): TimelineEntry {
    const cached = this.entryCache.get(entry.key);
    if (cached?.kind === entry.kind) {
      if (cached.kind === 'message' && entry.kind === 'message' && cached.view === entry.view)
        return cached;
      if (cached.kind === 'pending' && entry.kind === 'pending' && cached.entry === entry.entry)
        return cached;
    }
    this.entryCache.set(entry.key, entry);
    return entry;
  }

  private rebuild(): void {
    const self = this.selfId();
    const entries: TimelineEntry[] = [];
    const stored = new Set<string>();
    for (const view of this.replies) {
      const message = view.stored;
      if (message === undefined) continue;
      const own = message.senderId === self;
      if (own) stored.add(message.clientMsgId);
      const key = own ? `c:${view.clientMsgId}` : `m:${message.id}`;
      entries.push(this.entryFor({ kind: 'message', key, view, message, own }));
    }
    const pending = [...this.kept, ...this.outbox].sort((a, b) => a.order - b.order);
    const shown = new Set<string>();
    for (const entry of pending) {
      if (stored.has(entry.clientMsgId) || shown.has(entry.clientMsgId)) continue;
      shown.add(entry.clientMsgId);
      entries.push(this.entryFor({ kind: 'pending', key: `c:${entry.clientMsgId}`, entry }));
    }
    const live = new Set(entries.map((entry) => entry.key));
    for (const key of [...this.entryCache.keys()]) if (!live.has(key)) this.entryCache.delete(key);

    const previous = this.snapshot;
    // More on the device beyond the window, or more on the server than the device holds (asked
    // once the root's state is known).
    const hasOlder =
      this.replies.length >= this.limit ||
      (this.loaded &&
        (this.root !== undefined || this.rootVisible === false) &&
        this.olderOnServer());
    const next: ThreadSnapshot = {
      conversationId: this.conversationId,
      rootId: this.rootId,
      loaded: this.loaded,
      rootState: this.rootState(),
      ...(this.root === undefined ? {} : { root: this.root }),
      entries: sameItems(entries, previous.entries) ? previous.entries : entries,
      hasOlder,
      loading: this.loading,
      failed: this.failed,
    };
    if (
      next.loaded !== previous.loaded ||
      next.rootState !== previous.rootState ||
      next.root !== previous.root ||
      next.entries !== previous.entries ||
      next.hasOlder !== previous.hasOlder ||
      next.loading !== previous.loading ||
      next.failed !== previous.failed
    ) {
      this.snapshot = next;
      for (const listener of [...this.listeners]) listener();
    }
  }
}

function reuse(previous: MessageView | undefined, next: MessageView): MessageView {
  return previous !== undefined && previous.id === next.id && sameView(previous, next)
    ? previous
    : next;
}

function reuseAll(
  previous: readonly MessageView[],
  next: readonly MessageView[],
): readonly MessageView[] {
  const byId = new Map<string, MessageView>();
  for (const view of previous) if (view.id !== undefined) byId.set(view.id, view);
  return next.map((view) => {
    const old = view.id === undefined ? undefined : byId.get(view.id);
    return old !== undefined && sameView(old, view) ? old : view;
  });
}

/**
 * A thread of a conversation for the thread panel (see {@link ThreadWindow}): the root, the
 * newest replies with the user's pending ones, and the reads that complete them. Another root or
 * conversation starts a new window. It never marks anything as read.
 */
export function useThread(conversationId: string, rootId: string): Thread {
  const client = useChatClient();
  const cid = normalizeId(conversationId);
  const rid = normalizeId(rootId);
  const thread = useMemo(() => new ThreadWindow(client, cid, rid), [client, cid, rid]);
  useEffect(() => {
    thread.start();
    return () => {
      thread.stop();
    };
  }, [thread]);
  const snapshot = useSyncExternalStore(thread.subscribe, thread.getSnapshot);
  return useMemo(
    () => ({ ...snapshot, loadOlder: thread.loadOlder, retry: thread.retry }),
    [snapshot, thread],
  );
}
