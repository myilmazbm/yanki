import type {
  ChatClient,
  ConversationView,
  MessageMentions,
  MessageQuery,
  MessageView,
  OutboxEntry,
  ReactionGroup,
  StoredAttachment,
  StoredCallCard,
  StoredMessage,
  ValueSpan,
} from '@yanki/core';
import { useEffect, useMemo, useSyncExternalStore } from 'react';
import { useChatClient } from './context.js';
import { normalizeId, sameItems } from './equality.js';
import { keptTimelinesOf } from './keptTimelines.js';
import type { KeptTimelines } from './keptTimelines.js';

/**
 * One row of the main timeline (thread roots and plain messages; a thread reply is never a row,
 * "Thread (T1)"), `seq` ascending, the sends not acknowledged yet last in send order.
 *
 * `key` is stable for the life of a row and is what a virtualized list keys rows by: an own
 * message keeps the key of its send (`c:<clientMsgId>`), so the row of a pending send turns into
 * the stored message in place when the `Ack` arrives, without a remount; any other message is
 * `m:<id>`. An entry object keeps its identity while what it shows is unchanged (the same stored
 * message, the same pending layer, the same outbox state), so a memoized row re-renders only when
 * its message changed.
 */
export type TimelineEntry =
  | {
      readonly kind: 'message';
      readonly key: string;
      /**
       * The message as the UI shows it (docs/protocol.md "İstemci görünümünün sözlüğü"): draw
       * `view.displayBody` and `view.displayMentions` (an own edit still in the queue shows at
       * once), and treat a `delete` in `view.pending` as deleted.
       */
      readonly view: MessageView;
      /** The stored state (`view.stored`). */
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

/** Where a timeline opens (`useTimeline`'s `start`). */
export type TimelineStart =
  | { readonly at: 'latest' }
  /**
   * At the first unread root of another user above the read cursor `after` (its surroundings, not
   * paged there), however far the search reads; at the newest messages only when there is none.
   */
  | { readonly at: 'unread'; readonly after: bigint }
  /** A jump to the message with this `seq` (P19 (f)); see {@link Timeline.jumpTo}. */
  | { readonly at: 'seq'; readonly seq: bigint };

/**
 * How the window was last placed. `epoch` grows whenever the window is placed anew (opened, a
 * jump, back to the newest): the rows are then another stretch of the conversation, and a
 * virtualized list starts again (keyed by `epoch`) at `key` (`align`), or at the newest row when
 * `key` is absent.
 */
export interface TimelinePlacement {
  readonly epoch: number;
  readonly key?: string;
  readonly align: 'start' | 'center';
}

/**
 * A jump's state: `loading` (the window still shows what it showed), `shown` (the target is the
 * entry `key`), `notFound` (no visible message has that `seq`: deleted for good, not visible to
 * the user, or not in the conversation) or `failed` (its page could not be read: offline, or the
 * server refused; `jumpTo` again retries). On `notFound` and `failed` the window shows the newest
 * messages.
 */
export interface TimelineJump {
  readonly seq: bigint;
  readonly state: 'loading' | 'shown' | 'notFound' | 'failed';
  readonly key?: string;
}

/**
 * The window of a conversation's timeline the screen renders: a bounded stretch of the main
 * timeline, not necessarily its newest part.
 *
 * Contract for a virtualized list (react-virtuoso's `firstItemIndex`, docs/spike-c-message-list.md):
 * `entries[i]` has the absolute index `firstItemIndex + i`. Within one placement (`placement.epoch`)
 * loading older messages prepends entries and lowers `firstItemIndex` by exactly the number
 * prepended, and dropping rows at the top raises it by exactly the number dropped, so the rows
 * that stay keep their absolute index and the list does not jump. Newer messages, new messages and
 * pending sends append at the end. The window holds at most about `maxEntries` rows: when it grows
 * past that, it drops rows far from the rows on screen (`setVisibleRange`), at the end opposite to
 * where it grew. Deleted messages stay as tombstones (`message.deletedAt`).
 *
 * `hasNewer` says the window does not reach the newest message: new messages and pending sends
 * are not appended then (`loadNewer` walks there, `showLatest` goes there at once); a new send of
 * the user goes to the newest messages by itself.
 */
export interface TimelineSnapshot {
  readonly conversationId: string;
  readonly entries: readonly TimelineEntry[];
  readonly firstItemIndex: number;
  /** The first placement finished; before it `entries` is empty for lack of reading. */
  readonly loaded: boolean;
  readonly placement: TimelinePlacement;
  /**
   * The current jump; absent while the window is not a jump's (cleared by `showLatest`, and when
   * the reader of a shown jump reaches the newest message, see {@link Timeline.jumpTo}).
   */
  readonly jump?: TimelineJump;
  /** Older messages may exist (on the device or on the server); `loadOlder` fetches them. */
  readonly hasOlder: boolean;
  readonly loadingOlder: boolean;
  /** The last `loadOlder` could not reach the server; calling it again retries. */
  readonly olderFailed: boolean;
  /** The window does not reach the newest message; `loadNewer` fetches the next page. */
  readonly hasNewer: boolean;
  readonly loadingNewer: boolean;
  /** The last `loadNewer` could not reach the server; calling it again retries. */
  readonly newerFailed: boolean;
}

export interface Timeline extends TimelineSnapshot {
  /** Prepend the next older page: from the device first, then from the server. */
  readonly loadOlder: () => void;
  /** Append the next newer page (only while `hasNewer`): from the device, then the server. */
  readonly loadNewer: () => void;
  /**
   * Place the window around the message with this `seq` (P19 (f)): from the device when it holds
   * it, otherwise its surroundings are read with `ChatClient.loadAround` (a detached range). A
   * thread reply is shown at its root. Neither this nor reading the jump's window moves the read
   * cursor: `markSeen` is ignored while a jump is `loading` or `shown`, until the reader sees the
   * newest message (the window reaches it and `markSeen` reports it): the jump then ends (`jump`
   * is cleared, `placement` keeps the target's key) and what was seen counts again.
   */
  readonly jumpTo: (seq: bigint) => void;
  /** Place the window at the newest messages (and end the jump). */
  readonly showLatest: () => void;
  /**
   * The user saw the message with this `seq` (it was on screen while the page was readable). The
   * highest seen `seq` moves the read cursor (`ChatClient.markRead`, at most once a second); while
   * the timeline is not readable it is held and sent once it is. Once the newest row was seen and
   * the window reaches the newest message, the cursor goes to the conversation's contiguous
   * watermark `W` instead (`ConversationView.seqWatermark`: the replies above the newest root count
   * as read, docs/protocol.md).
   */
  readonly markSeen: (seq: bigint) => void;
  /** The absolute indices of the rows on screen (the list's rendered range). */
  readonly setVisibleRange: (start: number, end: number) => void;
  /**
   * A place for the screen's own state of this window, opaque to this package (the web app keeps
   * its virtual list's measured sizes there when the conversation is left). It belongs to the
   * window: a revisit that reopens a kept window finds it again, any other gets a new, empty one.
   * The screen checks what it put there before using it: the rows may differ.
   */
  readonly listState?: { current: unknown };
}

export interface TimelineOptions {
  /** Messages per page read (device and server). Default 50. */
  pageSize?: number;
  /** About how many rows the window holds at most (see {@link TimelineSnapshot}). Default 200. */
  maxEntries?: number;
  /**
   * The user can read the timeline now (the page is visible and focused, the app decides).
   * Default `true`. While `false`, {@link Timeline.markSeen} does not move the read cursor.
   */
  readable?: boolean;
  /** Where the window opens; read when the window is created (another conversation). */
  start?: TimelineStart;
}

/** Room below the first absolute index for every prepend a placement can see. */
export const TIMELINE_BASE_INDEX = 1_000_000_000;
const DEFAULT_PAGE_SIZE = 50;
const DEFAULT_MAX_ENTRIES = 200;
/** Rows read above the first unread message when a conversation opens there. */
const UNREAD_CONTEXT = 10;
/** Server pages read in a row when they bring no message of the main timeline (only replies). */
const MAX_EMPTY_FETCHES = 5;
/** `seq` per server page while looking for the first unread message (the history page's most). */
const UNREAD_SEARCH_PAGE = 100;

const EMPTY_ENTRIES: readonly TimelineEntry[] = Object.freeze([]);
const LATEST: TimelineStart = { at: 'latest' };

/** A stretch of `seq` held on the device without a hole: the live window or a detached range. */
interface Held {
  readonly from: bigint;
  /** `null`: the live window (it reaches the newest message). */
  readonly to: bigint | null;
}

interface Read {
  readonly rows: readonly MessageView[];
  /** The read reached the end of its held range: nothing more there on the device. */
  readonly edge: boolean;
}

class Superseded extends Error {
  override readonly name = 'Superseded';
}

// The keeping of stopped windows (keptTimelines.ts), defined inside the class so that it reads the
// window's private state; not part of the package's surface.
/** Keeps a window just stopped for a revisit, when it shows exactly what the store holds. */
let keepStopped: (kept: KeptTimelines<TimelineWindow>, timeline: TimelineWindow) => void;
/** The kept window of this conversation and these options, placed at its newest messages. */
let takeLatest: (
  kept: KeptTimelines<TimelineWindow>,
  conversationId: string,
  pageSize: number,
  maxEntries: number,
) => TimelineWindow | undefined;
/** A window in use again is no longer kept (React runs an effect's cleanup and setup again). */
let unkeep: (kept: KeptTimelines<TimelineWindow>, timeline: TimelineWindow) => void;
/** The window's `Timeline.listState`. */
let listStateOf: (timeline: TimelineWindow) => { current: unknown };

function keptKey(conversationId: string, pageSize: number, maxEntries: number): string {
  return `${conversationId}/${String(pageSize)}/${String(maxEntries)}`;
}

/**
 * The window behind {@link useTimeline}, outside React. It reads the message views of one
 * conversation's main timeline through `ChatClient.messageViews` (`roots: true`), only from the
 * held range it stands in (the live window or one detached range, P19 (f): a message the device
 * holds outside them, a thread page's root for example, is not part of the timeline), and reads
 * the window again when the conversation's `messagesVersion` grows. The pending sends come from
 * `ConversationView.outbox`. Work runs one step at a time; placing the window anew drops what was
 * still running for the previous placement.
 */
export class TimelineWindow {
  private rows: readonly MessageView[] = [];
  private firstIndex = TIMELINE_BASE_INDEX;
  /** The window reaches the newest message: new messages and pending sends append. */
  private tail = true;
  private outbox: readonly OutboxEntry[] = [];
  /** Pending sends shown until a read confirms they were stored (no flicker on the Ack). */
  private keptPending: readonly OutboxEntry[] = [];
  private readonly knownSends = new Set<string>();
  private version = -1;
  private hasOlder = true;
  /**
   * The first row was the lowest row of its held range on the device when last read. A message
   * stored below it afterwards (a hole filled, or an Ack or event that arrived after a higher
   * `seq`) belongs to the window then, and the next re-read takes it in.
   */
  private atBottom = false;
  private loadingOlder = false;
  private olderFailed = false;
  private loadingNewer = false;
  private newerFailed = false;
  private loaded = false;
  private placement: TimelinePlacement = { epoch: 0, align: 'start' };
  private jump: TimelineJump | undefined;
  /** Positions in `entries` of the rows on screen; `null` until the list reports them. */
  private visible: { start: number; end: number } | null = null;
  private snapshot: TimelineSnapshot;
  private readonly entryCache = new Map<string, TimelineEntry>();
  private readonly listeners = new Set<() => void>();
  private chain: Promise<void> = Promise.resolve();
  /** Grows with every stop and every placement: work of an older one is dropped. */
  private generation = 0;
  private refreshQueued = false;
  /** The store changed before the first placement finished: re-read once it has. */
  private changedWhilePlacing = false;
  private running = false;
  private unsubscribe: (() => void) | null = null;
  private readable = true;
  /**
   * The `messagesVersion` the rows were last wholly read at (a placement or a re-read that
   * finished): equal to `version` with nothing queued, the rows show exactly the store.
   */
  private readVersion = -2;
  /** `version` when the running placement began. */
  private placingAt = -2;
  private seen = -1n;
  /** The highest `seq` seen since the window was last placed (ends a jump at the newest row). */
  private seenHere = -1n;
  /**
   * Nothing seen moves the read cursor: the window opened at the newest messages because the
   * search for the first unread could not finish ({@link placeUnreadUnknown}). Lifted by the next
   * placement ({@link replan}): one the user asks for (a jump, or back to the newest messages from
   * a window that does not reach them), or the search made again once the connection opens anew.
   */
  private holdRead = false;
  /** Whether the connection was open when last looked at while {@link holdRead} is set. */
  private holdOpen = false;
  /**
   * The server's store was restored (docs/protocol.md, watermark rule 6): the rows on screen are of
   * the old line of history until the window is placed anew, and seeing them says nothing.
   */
  private oldLine = false;
  private initial: TimelineStart;
  /** `Timeline.listState`: the screen's, kept and dropped with the window. */
  private readonly listState: { current: unknown } = { current: undefined };

  constructor(
    private readonly client: ChatClient,
    readonly conversationId: string,
    private readonly pageSize: number = DEFAULT_PAGE_SIZE,
    start: TimelineStart = LATEST,
    private readonly maxEntries: number = DEFAULT_MAX_ENTRIES,
  ) {
    this.initial = start;
    this.snapshot = {
      conversationId,
      entries: EMPTY_ENTRIES,
      firstItemIndex: TIMELINE_BASE_INDEX,
      loaded: false,
      placement: this.placement,
      hasOlder: true,
      loadingOlder: false,
      olderFailed: false,
      hasNewer: false,
      loadingNewer: false,
      newerFailed: false,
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
    const current = this.current();
    this.running = true;
    this.generation += 1;
    this.refreshQueued = false;
    this.loadingOlder = false;
    this.loadingNewer = false;
    const unsubscribe = this.client.store.subscribe(() => {
      this.onStore();
    });
    // A test double may come without the engine or its events.
    const engine = this.client.engine as Partial<ChatClient['engine']> | undefined;
    const offRestored = engine?.on?.('restored', () => {
      this.onRestored();
    });
    this.unsubscribe = () => {
      unsubscribe();
      offRestored?.();
    };
    const view = this.client.store.conversation(this.conversationId);
    this.outbox = view?.outbox ?? [];
    for (const entry of this.outbox) this.knownSends.add(entry.clientMsgId);
    this.version = view?.messagesVersion ?? -1;
    if (this.loaded) {
      // A window that already shows what the store holds (a kept one, or React's second run of
      // the effect) is not read again; any other reads the store again.
      if (!current) this.queueRefresh();
    } else {
      const start = this.initial;
      this.enqueue((generation) => this.place(generation, start));
    }
  }

  stop(): void {
    this.running = false;
    this.generation += 1;
    this.unsubscribe?.();
    this.unsubscribe = null;
  }

  /**
   * The rows show exactly what the store holds for this conversation now: wholly read at its
   * current `messagesVersion` and outbox, and no re-read queued or a send waiting for one.
   */
  private current(): boolean {
    if (!this.loaded || this.refreshQueued || this.changedWhilePlacing) return false;
    if (this.keptPending.length > 0 || this.readVersion !== this.version) return false;
    const view = this.client.store.conversation(this.conversationId);
    return view?.messagesVersion === this.version && sameItems(view.outbox, this.outbox);
  }

  /**
   * Places a stopped window at the newest messages from its own rows, as a placement from the
   * store would place it: the newest page of the live window, the list at its end (one difference:
   * a whole short window keeps its own `hasOlder`, so a history start the server already reported
   * shows at once, where a first open shows the loading header first). Returns `false`
   * when its rows cannot give exactly that (they do not reach the newest message, a row of that
   * page lies outside the live window, or the page is short while older messages may exist).
   */
  private reopenAtLatest(): boolean {
    if (this.running || !this.current() || !this.tail) return false;
    const live: Held = { from: this.ranges().frontier + 1n, to: null };
    const whole = this.rows.length <= this.pageSize;
    const rows = whole ? this.rows : this.rows.slice(-this.pageSize);
    if (!rows.every((view) => inRange(view, live))) return false;
    if (rows.length < this.pageSize && (!this.atBottom || this.hasOlder)) return false;
    this.loadingOlder = false;
    this.loadingNewer = false;
    this.seen = -1n;
    this.holdRead = false;
    this.placingAt = this.version;
    this.commitPlacement(
      rows,
      { tail: true, bottom: whole && this.atBottom, hasOlder: !whole || this.hasOlder },
      undefined,
    );
    return true;
  }

  static {
    keepStopped = (kept, timeline) => {
      if (timeline.running || !timeline.tail || !timeline.current()) return;
      kept.put(
        keptKey(timeline.conversationId, timeline.pageSize, timeline.maxEntries),
        timeline.conversationId,
        timeline,
        { version: timeline.version, outbox: timeline.outbox },
      );
    };
    takeLatest = (kept, conversationId, pageSize, maxEntries) => {
      const timeline = kept.take(keptKey(conversationId, pageSize, maxEntries));
      return timeline?.reopenAtLatest() === true ? timeline : undefined;
    };
    unkeep = (kept, timeline) => {
      kept.drop(keptKey(timeline.conversationId, timeline.pageSize, timeline.maxEntries), timeline);
    };
    listStateOf = (timeline) => timeline.listState;
  }

  readonly loadOlder = (): void => {
    if (!this.running || this.loadingOlder || !this.hasOlder || !this.loaded) return;
    this.loadingOlder = true;
    this.rebuild();
    this.enqueue((generation) => this.older(generation));
  };

  readonly loadNewer = (): void => {
    if (!this.running || this.loadingNewer || this.tail || !this.loaded) return;
    this.loadingNewer = true;
    this.rebuild();
    this.enqueue((generation) => this.newer(generation));
  };

  readonly jumpTo = (seq: bigint): void => {
    if (!this.running) {
      this.initial = { at: 'seq', seq };
      return;
    }
    this.jump = { seq, state: 'loading' };
    this.replan({ at: 'seq', seq });
  };

  readonly showLatest = (): void => {
    if (!this.running) {
      this.initial = LATEST;
      return;
    }
    this.jump = undefined;
    this.replan(LATEST);
  };

  readonly markSeen = (seq: bigint): void => {
    if (this.oldLine) return;
    if (seq > this.seen) this.seen = seq;
    if (seq > this.seenHere) this.seenHere = seq;
    this.flushSeen();
  };

  readonly setVisibleRange = (start: number, end: number): void => {
    const from = start - this.firstIndex;
    const to = end - this.firstIndex;
    this.visible = { start: Math.max(0, from), end: Math.max(0, to) };
  };

  setReadable(readable: boolean): void {
    this.readable = readable;
    this.flushSeen();
  }

  private flushSeen(): void {
    if (!this.running || !this.readable || this.seen < 0n || this.holdRead) return;
    // A jump moves neither the read cursor nor the unread count (P19 (f)) ...
    if (this.jump?.state === 'loading') return;
    if (this.jump?.state === 'shown') {
      // ... until the reader reaches the newest message from there: the jump ends, and the
      // conversation is read like any other (new messages included).
      const newest = this.rows.at(-1)?.seq;
      if (!this.tail || newest === undefined || this.seenHere < newest) return;
      this.jump = undefined;
      this.rebuild();
    }
    const view = this.client.store.conversation(this.conversationId);
    const seq = this.readTo(view);
    if (view !== undefined && seq <= view.lastReadSeq) return;
    this.client.markRead(this.conversationId, seq);
  }

  /**
   * The read report: the highest `seq` seen, or the conversation's contiguous watermark `W` once
   * the reader is at its end (docs/protocol.md "Okundu (M3 değişikliği)": `MarkRead{seq: W}`, the
   * replies count as read): the window reaches the newest message, its newest row was seen, and
   * its rows were read at the view's version, so no root at or below `W` is missing from them.
   */
  private readTo(view: ConversationView | undefined): bigint {
    const watermark = view?.seqWatermark;
    if (view === undefined || watermark === undefined || watermark <= this.seen) return this.seen;
    if (!this.tail || this.refreshQueued || this.readVersion !== view.messagesVersion)
      return this.seen;
    const newest = this.rows.at(-1)?.seq;
    return newest !== undefined && this.seenHere >= newest ? watermark : this.seen;
  }

  /**
   * The held conversations start over on another line of history: the `seq` seen so far name
   * messages the reader never saw, so none of them moves the cursor. The window is placed as if the
   * conversation was opened now. Comes before the store shows the new state (`restored` precedes
   * `changed`), hence the start that is read when the placement runs.
   */
  private onRestored(): void {
    this.oldLine = true;
    this.seen = -1n;
    this.seenHere = -1n;
    this.jump = undefined;
    this.replan(() => {
      const view = this.client.store.conversation(this.conversationId);
      return view !== undefined && view.unread > 0n
        ? { at: 'unread', after: view.lastReadSeq }
        : LATEST;
    });
  }

  private onStore(): void {
    const view = this.client.store.conversation(this.conversationId);
    if (view === undefined) return;
    if (this.holdRead) {
      // The search for the first unread failed: it is made again once the connection opens anew
      // (the server is likely readable again), and the window is placed where it finds.
      const open = this.client.store.getState().connection === 'open';
      const reopened = open && !this.holdOpen;
      this.holdOpen = open;
      if (reopened) {
        this.jump = undefined;
        this.replan({ at: 'unread', after: view.lastReadSeq });
        return;
      }
    }
    if (!sameItems(view.outbox, this.outbox)) {
      // Keep the sends that left the outbox until the re-read shows them stored.
      const next = new Set(view.outbox.map((entry) => entry.clientMsgId));
      this.keptPending = [
        ...this.keptPending,
        ...this.outbox.filter((entry) => !next.has(entry.clientMsgId)),
      ];
      this.outbox = view.outbox;
      let sent = false;
      for (const entry of view.outbox) {
        if (this.knownSends.has(entry.clientMsgId)) continue;
        this.knownSends.add(entry.clientMsgId);
        if (entry.parentId === undefined) sent = true;
      }
      if (sent && this.loaded && !this.tail) {
        // The user wrote a message: it is shown where it goes, at the newest messages.
        this.showLatest();
        return;
      }
      this.rebuild();
      this.queueRefresh();
    }
    if (view.messagesVersion !== this.version) {
      this.version = view.messagesVersion;
      this.queueRefresh();
    }
    this.flushSeen();
  }

  /** Places the window anew: everything queued or running for the previous placement is dropped. */
  private replan(start: TimelineStart | (() => TimelineStart)): void {
    if (this.holdRead) {
      // What was seen while held lies above rows never shown: it moves no cursor later either.
      this.holdRead = false;
      this.seen = -1n;
    }
    this.generation += 1;
    this.refreshQueued = false;
    this.loadingOlder = false;
    this.loadingNewer = false;
    this.chain = Promise.resolve();
    this.rebuild();
    this.enqueue((generation) =>
      this.place(generation, typeof start === 'function' ? start() : start),
    );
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
    if (!this.loaded) {
      // The placement's read may have run before this change (an Ack or an event that arrived
      // while the conversation opened): it is read again once the window stands.
      this.changedWhilePlacing = true;
      return;
    }
    if (this.refreshQueued) return;
    this.refreshQueued = true;
    this.enqueue(async (generation) => {
      this.refreshQueued = false;
      await this.refresh(generation);
    });
  }

  private check(generation: number): void {
    if (generation !== this.generation) throw new Superseded();
  }

  // ---- Held ranges ----------------------------------------------------------------------------

  private ranges(): { detached: readonly ValueSpan[]; frontier: bigint; visibleFrom: bigint } {
    const view = this.client.store.conversation(this.conversationId);
    const detached = view?.detachedRanges ?? [];
    // A test double may come without the engine.
    const engine = this.client.engine as ChatClient['engine'] | undefined;
    const stored = engine?.conversation(this.conversationId);
    const highest = detached.at(-1)?.to ?? 0n;
    return {
      detached,
      // Without the engine's row (a test double), nothing below the highest detached range is
      // part of the live window.
      frontier: stored?.historyFrontier ?? highest,
      visibleFrom: stored?.visibleFromSeq ?? 1n,
    };
  }

  /** The held range that contains `seq`, if any. */
  private heldAt(seq: bigint): Held | undefined {
    const { detached, frontier } = this.ranges();
    for (const range of detached) if (range.from <= seq && seq <= range.to) return range;
    return seq > frontier ? { from: frontier + 1n, to: null } : undefined;
  }

  /** The next held range above `range` (the live window last). */
  private heldAbove(range: Held): Held | undefined {
    if (range.to === null) return undefined;
    const { detached, frontier } = this.ranges();
    const top = range.to;
    const next = detached.find((candidate) => candidate.from > top);
    return next ?? { from: frontier + 1n, to: null };
  }

  /** Whether visible messages may exist below `range` that the device does not hold. */
  private canFetchBelow(range: Held): boolean {
    return range.from > this.ranges().visibleFrom;
  }

  // ---- Reads ----------------------------------------------------------------------------------

  private async views(query: MessageQuery, generation: number): Promise<MessageView[]> {
    const views = await this.client.messageViews(this.conversationId, { ...query, roots: true });
    this.check(generation);
    return views;
  }

  /** Up to `limit` rows of `range` below `below` (exclusive), `seq` ascending. */
  private async readBelow(
    below: bigint,
    range: Held,
    limit: number,
    generation: number,
  ): Promise<Read> {
    const raw = await this.views({ beforeSeq: below, limit }, generation);
    const rows = raw.filter((view) => inRange(view, range));
    return { rows, edge: rows.length < raw.length || raw.length < limit };
  }

  /** Up to `limit` rows of `range` above `above` (exclusive), `seq` ascending. */
  private async readAbove(
    above: bigint,
    range: Held,
    limit: number,
    generation: number,
  ): Promise<Read> {
    const raw = await this.views({ afterSeq: above, limit }, generation);
    const rows = raw.filter((view) => inRange(view, range));
    return { rows, edge: rows.length < raw.length || raw.length < limit };
  }

  // ---- Placement ------------------------------------------------------------------------------

  private async place(generation: number, start: TimelineStart): Promise<void> {
    this.placingAt = this.version;
    try {
      if (start.at === 'seq') {
        await this.placeAtSeq(generation, start.seq);
      } else if (start.at === 'unread') {
        await this.placeAtUnread(generation, start.after);
      } else {
        await this.placeLatest(generation);
      }
    } catch (error) {
      if (error instanceof Superseded) return;
      throw error;
    }
  }

  private async placeLatest(generation: number, jump?: TimelineJump): Promise<void> {
    const { frontier } = this.ranges();
    const live: Held = { from: frontier + 1n, to: null };
    const read = await this.views({ limit: this.pageSize }, generation);
    const rows = read.filter((view) => inRange(view, live));
    const edge = rows.length < read.length || read.length < this.pageSize;
    this.commitPlacement(
      rows,
      { tail: true, bottom: edge, hasOlder: !edge || this.canFetchBelow(live) },
      jump,
    );
    // Less than a page on the device: the server may hold more (a conversation opened for the
    // first time on this device holds nothing yet).
    if (rows.length < this.pageSize && this.hasOlder) {
      this.loadingOlder = true;
      this.rebuild();
      await this.older(generation);
    }
  }

  /**
   * Opens at the first unread root of another user that is not deleted (docs/m3-plan.md (bw),
   * P20 (ha) 1), with a few rows above it. The search reads on from the read cursor however far
   * that message lies: the rows the device holds first, then the server's history page by page
   * (`loadAround`, newer pages of {@link UNREAD_SEARCH_PAGE} `seq`), every step moving strictly
   * upwards; the window stays unplaced meanwhile (`loaded` is `false`: the loading state). Only
   * when there is no such message up to the newest one (everything unread is replies, the user's
   * own or deleted rows) does it open at the newest messages. When the server cannot be read, it
   * opens at the newest messages the device holds and moves no read cursor ({@link holdRead}).
   */
  private async placeAtUnread(generation: number, after: bigint): Promise<void> {
    // Nothing visible lies below the visibility floor (a member added without the history).
    const { visibleFrom } = this.ranges();
    const start = after + 1n < visibleFrom ? visibleFrom - 1n : after;
    let cursor = start;
    let range = this.heldAt(cursor + 1n);
    for (let step = 0; ; step += 1) {
      if (range === undefined) {
        // Not on the device: its surroundings are read (a detached range, or the live window).
        const around = await this.searchPage(generation, cursor + 1n, 'around');
        range = around === undefined ? undefined : this.heldAt(cursor + 1n);
        if (range === undefined) return this.placeUnreadUnknown(generation);
      }
      // The first read takes the rows below the cursor with it (one round trip in the usual case).
      const [above, below] = await Promise.all([
        this.readAbove(cursor, range, this.pageSize, generation),
        step === 0 ? this.readBelow(cursor + 1n, range, UNREAD_CONTEXT, generation) : undefined,
      ]);
      const first = above.rows.find((view) => this.unreadOfOther(view));
      // The live window may have holes above W (missed while away, filled later under rule 4):
      // they are filled before a root above W is chosen or "none" is concluded. A fill that does
      // not raise W ends the search as unknown, so the search cannot loop.
      const hole = range.to === null ? this.liveHole() : undefined;
      if (hole !== undefined && (first?.seq === undefined ? above.edge : first.seq > hole)) {
        if ((await this.searchPage(generation, hole, 'newer')) === undefined)
          return this.placeUnreadUnknown(generation);
        const next = this.liveHole();
        if (next !== undefined && next <= hole) return this.placeUnreadUnknown(generation);
        // Read again from W, never from below the read cursor.
        if (cursor > hole) cursor = hole > start ? hole : start;
        range = this.heldAt(cursor + 1n);
        continue;
      }
      if (first?.seq !== undefined) {
        if (below !== undefined) this.commitUnread(first, range, below, above);
        else await this.placeAtFirstUnread(generation, first, first.seq, range);
        return;
      }
      const last = above.rows.at(-1)?.seq;
      if (!above.edge && last !== undefined) {
        cursor = last;
        continue;
      }
      // None up to the newest message: the only case that opens there.
      if (range.to === null) {
        await this.placeLatest(generation);
        return;
      }
      // The range is read to its end: the server's next page above it.
      const top = range.to;
      if (top > cursor) cursor = top;
      const newer = await this.searchPage(generation, top, 'newer');
      if (newer === undefined) return this.placeUnreadUnknown(generation);
      const grown = this.heldAt(top);
      if (grown !== undefined && (grown.to === null || grown.to > top)) {
        range = grown;
        continue;
      }
      // Nothing visible up to the next held range (the live window last); a page that moved
      // nothing although more is said to exist ends the search rather than read it again.
      range = newer.hasNewer ? undefined : this.heldAbove(range);
      if (range === undefined) return this.placeUnreadUnknown(generation);
    }
  }

  /** `W` while the live window has holes above it (`lastSeq > W`); `undefined` without any. */
  private liveHole(): bigint | undefined {
    const view = this.client.store.conversation(this.conversationId);
    const watermark = view?.seqWatermark;
    if (view === undefined || watermark === undefined) return undefined;
    return view.lastSeq > watermark ? watermark : undefined;
  }

  /** One server page of the search for the first unread; `undefined` when it could not be read. */
  private async searchPage(
    generation: number,
    seq: bigint,
    direction: 'around' | 'newer',
  ): Promise<{ hasNewer: boolean } | undefined> {
    let load: { hasNewer: boolean } | undefined;
    try {
      load = await this.client.loadAround(
        this.conversationId,
        seq,
        direction,
        direction === 'around' ? this.pageSize : UNREAD_SEARCH_PAGE,
      );
    } catch {
      load = undefined;
    }
    this.check(generation);
    return load;
  }

  /** A root of another user, not deleted: what a conversation with unread messages opens at. */
  private unreadOfOther(view: MessageView): boolean {
    const message = view.stored;
    return (
      message !== undefined &&
      message.senderId !== this.selfId() &&
      message.deletedAt === undefined &&
      !view.pending.includes('delete')
    );
  }

  private async placeAtFirstUnread(
    generation: number,
    first: MessageView,
    seq: bigint,
    range: Held,
  ): Promise<void> {
    const [below, above] = await Promise.all([
      this.readBelow(seq, range, UNREAD_CONTEXT, generation),
      this.readAbove(seq - 1n, range, this.pageSize, generation),
    ]);
    this.commitUnread(first, range, below, above);
  }

  /** Places the window at `first`: `below` (a few rows above it on screen), then `above`. */
  private commitUnread(first: MessageView, range: Held, below: Read, above: Read): void {
    this.commitPlacement(
      [...below.rows, ...above.rows],
      {
        tail: range.to === null && above.edge,
        bottom: below.edge,
        hasOlder: !below.edge || this.canFetchBelow(range),
        key: this.keyOf(first),
        align: 'start',
      },
      undefined,
    );
  }

  /**
   * The search for the first unread could not finish (offline, or the server refused): the newest
   * messages the device holds are shown, and nothing seen there moves the read cursor, since what
   * lies between it and them was not shown. The search is made again when the connection opens
   * anew; a jump, `showLatest` (which the screen calls only from a window that does not reach the
   * newest messages) or the next open lifts the hold too. The user's own root send still moves the
   * cursor on the server (docs/protocol.md), as everywhere.
   */
  private async placeUnreadUnknown(generation: number): Promise<void> {
    this.holdRead = true;
    this.holdOpen = this.client.store.getState().connection === 'open';
    await this.placeLatest(generation);
  }

  private async placeAtSeq(generation: number, seq: bigint): Promise<void> {
    let target: MessageView | undefined;
    try {
      target = await this.findTarget(generation, seq);
    } catch (error) {
      if (error instanceof Superseded) throw error;
      await this.placeLatest(generation, { seq, state: 'failed' });
      return;
    }
    const range = target?.seq === undefined ? undefined : this.heldAt(target.seq);
    if (target?.seq === undefined || range === undefined) {
      await this.placeLatest(generation, { seq, state: 'notFound' });
      return;
    }
    const half = Math.max(1, Math.floor(this.pageSize / 2));
    const [below, above] = await Promise.all([
      this.readBelow(target.seq + 1n, range, half, generation),
      this.readAbove(target.seq, range, half, generation),
    ]);
    const key = this.keyOf(target);
    const rows = [...below.rows, ...above.rows];
    if (!rows.some((view) => view.seq === target.seq)) {
      await this.placeLatest(generation, { seq, state: 'notFound' });
      return;
    }
    this.commitPlacement(
      rows,
      {
        tail: range.to === null && above.edge,
        bottom: below.edge,
        hasOlder: !below.edge || this.canFetchBelow(range),
        key,
        align: 'center',
      },
      { seq, state: 'shown', key },
    );
  }

  /**
   * The row a jump to `seq` shows: the message itself, or the root of a reply. Its page is read
   * from the server when the device does not hold it. `undefined`: no such visible message.
   * Rejects when the page could not be read.
   */
  private async findTarget(generation: number, seq: bigint): Promise<MessageView | undefined> {
    const lookup = async (): Promise<MessageView | undefined> => {
      if (this.heldAt(seq) === undefined) return undefined;
      const [found] = await this.client.messageViews(this.conversationId, {
        afterSeq: seq - 1n,
        limit: 1,
      });
      this.check(generation);
      return found?.seq === seq ? found : undefined;
    };
    let found = await lookup();
    if (found === undefined && this.heldAt(seq) === undefined) {
      await this.client.loadAround(this.conversationId, seq);
      this.check(generation);
      found = await lookup();
    }
    const parentId = found?.stored?.parentId;
    if (parentId === undefined) return found;
    // A thread reply: its root is the row of the main timeline (the thread opens from there). An
    // old root the device does not hold is read with the thread's first page (it moves no
    // watermark), then its surroundings like any other target.
    const rootView = async (): Promise<MessageView | undefined> => {
      const view = await this.client.messageView(this.conversationId, { messageId: parentId });
      this.check(generation);
      return view;
    };
    let root = await rootView();
    if (root?.seq === undefined) {
      const thread = await this.client.loadThread(this.conversationId, parentId, { limit: 1 });
      this.check(generation);
      if (!thread.rootVisible) return undefined;
      root = await rootView();
    }
    if (root?.seq !== undefined && this.heldAt(root.seq) === undefined) {
      await this.client.loadAround(this.conversationId, root.seq);
      this.check(generation);
      root = await rootView();
    }
    return root?.seq !== undefined && this.heldAt(root.seq) !== undefined ? root : undefined;
  }

  private commitPlacement(
    rows: readonly MessageView[],
    place: {
      tail: boolean;
      bottom: boolean;
      hasOlder: boolean;
      key?: string;
      align?: 'start' | 'center';
    },
    jump: TimelineJump | undefined,
  ): void {
    this.rows = [];
    this.replace(rows);
    this.firstIndex = TIMELINE_BASE_INDEX;
    this.tail = place.tail;
    this.atBottom = place.bottom;
    this.hasOlder = place.hasOlder;
    this.olderFailed = false;
    this.newerFailed = false;
    this.keptPending = [];
    this.visible = null;
    this.placement = {
      epoch: this.placement.epoch + 1,
      align: place.align ?? 'start',
      ...(place.key === undefined ? {} : { key: place.key }),
    };
    this.jump = jump;
    this.seenHere = -1n;
    this.oldLine = false;
    this.loaded = true;
    this.readVersion = this.placingAt;
    this.trim(place.key === undefined ? 'top' : 'both');
    this.rebuild();
    if (this.changedWhilePlacing) {
      this.changedWhilePlacing = false;
      this.queueRefresh();
    }
  }

  // ---- Growing and re-reading -----------------------------------------------------------------

  private async older(generation: number): Promise<void> {
    try {
      await this.olderSteps(generation);
    } catch (error) {
      if (!(error instanceof Superseded)) throw error;
    } finally {
      if (generation === this.generation) {
        this.loadingOlder = false;
        this.rebuild();
      }
    }
  }

  private async olderSteps(generation: number): Promise<void> {
    for (let fetches = 0; ;) {
      const low = this.rows[0]?.seq;
      const range: Held | undefined =
        low === undefined ? { from: this.ranges().frontier + 1n, to: null } : this.heldAt(low);
      if (range === undefined) {
        this.hasOlder = false;
        return;
      }
      const local =
        low === undefined
          ? await this.readNewest(range, generation)
          : await this.readBelow(low, range, this.pageSize, generation);
      if (local.rows.length > 0) {
        this.prepend(local.rows);
        this.atBottom = local.edge;
        this.hasOlder = !local.edge || this.canFetchBelow(range);
        return;
      }
      this.atBottom = true;
      if (!this.canFetchBelow(range) || fetches >= MAX_EMPTY_FETCHES) {
        this.hasOlder = this.canFetchBelow(range) && fetches >= MAX_EMPTY_FETCHES;
        return;
      }
      fetches += 1;
      let more: boolean;
      try {
        more =
          range.to === null
            ? await this.client.loadOlder(this.conversationId, this.pageSize)
            : (
                await this.client.loadAround(
                  this.conversationId,
                  range.from,
                  'older',
                  this.pageSize,
                )
              ).hasOlder;
        this.olderFailed = false;
      } catch {
        // Offline or the server refused: what the device holds is shown; a later call retries.
        this.check(generation);
        this.olderFailed = true;
        this.hasOlder = true;
        return;
      }
      this.check(generation);
      if (!more && this.heldAt(range.from - 1n) === undefined) {
        // The server has nothing visible below: what it just stored (if anything) is the rest.
        const rest =
          low === undefined
            ? await this.readNewest(range, generation)
            : await this.readBelow(low, this.heldAt(low) ?? range, this.pageSize, generation);
        if (rest.rows.length > 0) this.prepend(rest.rows);
        this.atBottom = rest.edge;
        this.hasOlder = false;
        return;
      }
    }
  }

  private async readNewest(range: Held, generation: number): Promise<Read> {
    const raw = await this.views({ limit: this.pageSize }, generation);
    const rows = raw.filter((view) => inRange(view, range));
    return { rows, edge: rows.length < raw.length || raw.length < this.pageSize };
  }

  private async newer(generation: number): Promise<void> {
    try {
      await this.newerSteps(generation);
    } catch (error) {
      if (!(error instanceof Superseded)) throw error;
    } finally {
      if (generation === this.generation) {
        this.loadingNewer = false;
        this.rebuild();
      }
    }
  }

  private async newerSteps(generation: number): Promise<void> {
    for (let fetches = 0; ;) {
      const high = this.rows.at(-1)?.seq;
      const range = high === undefined ? undefined : this.heldAt(high);
      if (high === undefined || range === undefined) {
        await this.placeLatest(generation, this.jump);
        return;
      }
      const local = await this.readAbove(high, range, this.pageSize, generation);
      if (local.rows.length > 0) {
        this.append(local.rows);
        if (range.to === null && local.edge) this.reachTail();
        return;
      }
      if (range.to === null) {
        this.reachTail();
        return;
      }
      if (fetches >= MAX_EMPTY_FETCHES) return;
      fetches += 1;
      let more: boolean;
      try {
        more = (await this.client.loadAround(this.conversationId, range.to, 'newer', this.pageSize))
          .hasNewer;
        this.newerFailed = false;
      } catch {
        this.check(generation);
        this.newerFailed = true;
        return;
      }
      this.check(generation);
      const now = this.heldAt(high);
      if (!more && now?.to !== null && now?.to === range.to) {
        // Nothing visible between this range and the next held one: continue in that one.
        const next = this.heldAbove(range);
        if (next === undefined) return;
        const rest = await this.readAbove(high, next, this.pageSize, generation);
        if (rest.rows.length > 0) this.append(rest.rows);
        if (next.to === null && rest.edge) this.reachTail();
        return;
      }
    }
  }

  private reachTail(): void {
    this.tail = true;
    this.newerFailed = false;
  }

  private async refresh(generation: number): Promise<void> {
    const at = this.version;
    try {
      let low = this.rows[0]?.seq;
      if (low === undefined) {
        if (!this.tail) return;
        const range: Held = { from: this.ranges().frontier + 1n, to: null };
        const read = await this.readNewest(range, generation);
        this.replace(read.rows);
        this.atBottom = read.edge;
      } else {
        // Stored below the first row since the last read while that row was the lowest held one
        // (the other writer's first message filled in after the own send's Ack, say): it belongs
        // to the window and is prepended like an older page (the rows shown keep their indices).
        const bottom = this.atBottom ? this.heldAt(low) : undefined;
        if (bottom !== undefined) {
          const below = await this.readBelow(low, bottom, this.pageSize, generation);
          if (below.rows.length > 0) this.prepend(below.rows);
          if (!below.edge) {
            this.atBottom = false;
            this.hasOlder = true;
          }
          low = this.rows[0]?.seq ?? low;
        }
        if (this.heldAt(low) === undefined) {
          // The window's first rows are in no held range any more: the engine skipped a gap above
          // them while the conversation was open (a long sleep or a long time offline, rule 4:
          // the frontier rose above them), or the visibility frontier rose. Rows still held stay;
          // a window left wholly below the frontier no longer reaches the newest messages.
          const kept = this.rows.findIndex(
            (view) => view.seq !== undefined && this.heldAt(view.seq) !== undefined,
          );
          if (kept > 0 && (this.visible === null || this.visible.start >= kept)) {
            this.dropTop(kept);
            low = this.rows[0]?.seq ?? low;
          } else if (kept > 0) {
            // The reader is on the rows below the frontier: they keep the place, as in a window
            // wholly below it. The rows above it go (between them lies what the gap skipped);
            // `loadNewer` places the window at the newest messages.
            this.rows = this.rows.slice(0, kept);
            this.tail = false;
          } else if (kept < 0 && this.tail) {
            // A reader at the window's end (or one the list has not reported yet) is taken to the
            // newest messages, where they were; one scrolled up keeps the place and the list
            // offers the newest messages ("Yeni mesajlar var"; `loadNewer` places them there).
            if (this.atEnd()) {
              this.placingAt = at;
              await this.placeLatest(generation);
              return;
            }
            this.tail = false;
          }
        }
        // The whole window again: an edit, a reaction or a delete anywhere in it changes a view.
        const range = this.heldAt(low) ?? { from: low, to: this.rows.at(-1)?.seq ?? low };
        const high = this.rows.at(-1)?.seq ?? low;
        const limit = this.rows.length + (this.tail ? this.pageSize : 1);
        const read = await this.readAbove(low - 1n, range, limit, generation);
        let rows = read.rows;
        // More new messages than one page since the last read: the rest comes with `loadNewer`.
        if (!this.tail) rows = rows.filter((view) => (view.seq ?? 0n) <= high);
        else if (!read.edge) this.tail = false;
        this.replace(rows);
        // A reader far above the newest rows keeps them; one at the bottom keeps the newest.
        this.trim('both');
      }
      this.keptPending = [];
      this.readVersion = at;
      this.rebuild();
      // A seen report held back while this re-read was queued may now reach W: a reply that left
      // the rows unchanged re-renders nothing, so no new report would come from the screen.
      this.flushSeen();
    } catch (error) {
      if (!(error instanceof Superseded)) throw error;
    }
  }

  private prepend(rows: readonly MessageView[]): void {
    const low = this.rows[0]?.seq;
    const fresh = low === undefined ? rows : rows.filter((view) => (view.seq ?? 0n) < low);
    this.firstIndex -= fresh.length;
    if (this.visible !== null) {
      this.visible = {
        start: this.visible.start + fresh.length,
        end: this.visible.end + fresh.length,
      };
    }
    this.replace([...fresh, ...this.rows]);
    this.trim('bottom');
    this.rebuild();
  }

  private append(rows: readonly MessageView[]): void {
    const high = this.rows.at(-1)?.seq;
    const fresh = high === undefined ? rows : rows.filter((view) => (view.seq ?? 0n) > high);
    this.replace([...this.rows, ...fresh]);
    this.trim('top');
    this.rebuild();
  }

  /**
   * Keeps the window at about `maxEntries` rows: drops rows far from the ones on screen, at the
   * end the window did not just grow at (`top`: it grew at the bottom; `bottom`: at the top).
   */
  private trim(side: 'top' | 'bottom' | 'both'): void {
    let excess = this.rows.length - this.maxEntries;
    if (excess <= 0) return;
    const margin = this.pageSize;
    const focus = this.placementIndex();
    const visible = this.visible ?? { start: focus, end: focus };
    if (side === 'bottom' || side === 'both') {
      const room = Math.max(0, this.rows.length - 1 - (visible.end + margin));
      const drop = Math.min(excess, room);
      if (drop > 0) {
        this.rows = this.rows.slice(0, this.rows.length - drop);
        this.tail = false;
        excess -= drop;
      }
    }
    if (side === 'top' || side === 'both') {
      const drop = Math.min(excess, Math.max(0, visible.start - margin));
      if (drop > 0) {
        this.rows = this.rows.slice(drop);
        this.firstIndex += drop;
        this.hasOlder = true;
        this.atBottom = false;
        if (this.visible !== null) {
          this.visible = { start: this.visible.start - drop, end: this.visible.end - drop };
        }
      }
    }
  }

  /** Drops the first `count` rows (the shown ones keep their absolute indices). */
  private dropTop(count: number): void {
    this.rows = this.rows.slice(count);
    this.firstIndex += count;
    this.hasOlder = true;
    this.atBottom = false;
    if (this.visible !== null) {
      this.visible = {
        start: Math.max(0, this.visible.start - count),
        end: Math.max(0, this.visible.end - count),
      };
    }
  }

  /** The list shows the window's last row (or has not said what it shows yet). */
  private atEnd(): boolean {
    return this.visible === null || this.visible.end >= this.rows.length - 1;
  }

  /** Position of the placement's row (the newest row without one). */
  private placementIndex(): number {
    const { key } = this.placement;
    if (key !== undefined) {
      const index = this.rows.findIndex((view) => this.keyOf(view) === key);
      if (index >= 0) return index;
    }
    return Math.max(0, this.rows.length - 1);
  }

  /** Takes a new window of rows, reusing the views whose content did not change. */
  private replace(next: readonly MessageView[]): void {
    const previous = new Map<string, MessageView>();
    for (const view of this.rows) if (view.id !== undefined) previous.set(view.id, view);
    this.rows = next.map((view) => {
      const old = view.id === undefined ? undefined : previous.get(view.id);
      return old !== undefined && sameView(old, view) ? old : view;
    });
  }

  // ---- Entries --------------------------------------------------------------------------------

  private selfId(): string | null {
    return this.client.store.getState().userId;
  }

  private keyOf(view: MessageView): string {
    return view.stored?.senderId === this.selfId() ? `c:${view.clientMsgId}` : `m:${view.id ?? ''}`;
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
    for (const view of this.rows) {
      const message = view.stored;
      if (message === undefined) continue;
      const own = message.senderId === self;
      if (own) stored.add(message.clientMsgId);
      entries.push(this.entryFor({ kind: 'message', key: this.keyOf(view), view, message, own }));
    }
    if (this.tail) {
      const pending = [...this.keptPending, ...this.outbox]
        .filter((entry) => entry.parentId === undefined)
        .sort((a, b) => a.order - b.order);
      const shown = new Set<string>();
      for (const entry of pending) {
        if (stored.has(entry.clientMsgId) || shown.has(entry.clientMsgId)) continue;
        shown.add(entry.clientMsgId);
        entries.push(this.entryFor({ kind: 'pending', key: `c:${entry.clientMsgId}`, entry }));
      }
    }
    const live = new Set(entries.map((entry) => entry.key));
    for (const key of [...this.entryCache.keys()]) {
      if (!live.has(key)) this.entryCache.delete(key);
    }
    const previous = this.snapshot;
    const next: TimelineSnapshot = {
      conversationId: this.conversationId,
      entries: sameItems(entries, previous.entries) ? previous.entries : entries,
      firstItemIndex: this.firstIndex,
      loaded: this.loaded,
      placement: this.placement,
      ...(this.jump === undefined ? {} : { jump: this.jump }),
      hasOlder: this.hasOlder,
      loadingOlder: this.loadingOlder,
      olderFailed: this.olderFailed,
      hasNewer: !this.tail,
      loadingNewer: this.loadingNewer,
      newerFailed: this.newerFailed,
    };
    if (
      next.entries !== previous.entries ||
      next.firstItemIndex !== previous.firstItemIndex ||
      next.loaded !== previous.loaded ||
      next.placement !== previous.placement ||
      next.jump !== previous.jump ||
      next.hasOlder !== previous.hasOlder ||
      next.loadingOlder !== previous.loadingOlder ||
      next.olderFailed !== previous.olderFailed ||
      next.hasNewer !== previous.hasNewer ||
      next.loadingNewer !== previous.loadingNewer ||
      next.newerFailed !== previous.newerFailed
    ) {
      this.snapshot = next;
      for (const listener of [...this.listeners]) listener();
    }
  }
}

function inRange(view: MessageView, range: Held): boolean {
  const seq = view.seq;
  return seq !== undefined && seq >= range.from && (range.to === null || seq <= range.to);
}

/**
 * Two views of one message show the same thing (a re-read keeps the older object then, and the
 * memoized row does not render again). Every field of the view and of its stored state is
 * compared, not the `rev` alone: two states of one `rev` can differ. The `Ack` of a file message
 * stores the upload's states as an estimate at rev 0 and the own `MessageAppended` replaces them
 * with the exact ones at the same rev ("Gönderim (M4)" step 10, `applySendAck`); an `Ack` without
 * `createdAt` stores the local time until the event brings the server's. A row draws its stored
 * state and its view (the time, the files' states and previews, the deleted and edited marks, the
 * actions it offers), so a field left out here is a row that can stay stale. The tables below
 * name every field of `MessageView`, `StoredMessage`, `StoredAttachment` and (M5) `StoredCallCard`:
 * a field added to one of them does not compile until it says how it is compared. The three nested types are compared
 * by hand (`sameMentions`, `sameReactions`, the `thread` line; tables for them measured about a
 * fifth slower in a micro-benchmark of the comparison); their guard is the test typed over every field of `MessageMentions`, `ReactionGroup`
 * and `ThreadSummary` (`test/same-view.test.tsx`): a field added to one of them does not compile
 * there, and fails there until it is compared here.
 */
export function sameView(a: MessageView, b: MessageView): boolean {
  if (a === b) return true;
  // A view without its stored state is a send not acknowledged yet: never kept.
  if (a.stored === undefined || b.stored === undefined) return false;
  return sameFields(VIEW_FIELDS, VIEW_KEYS, a, b);
}

type Same<T> = (a: T, b: T) => boolean;
type Fields<T> = { readonly [K in keyof Required<T>]: Same<T[K]> };

const is: Same<unknown> = Object.is;

function sameFields<T>(fields: Fields<T>, keys: readonly (keyof T)[], a: T, b: T): boolean {
  for (const key of keys) {
    if (!(fields[key] as Same<T[keyof T]>)(a[key], b[key])) return false;
  }
  return true;
}

function keysOf<T>(fields: Fields<T>): readonly (keyof T)[] {
  return Object.keys(fields) as (keyof T)[];
}

/** A file as its tile draws it: every field (name, size, kind, box, placeholder, state, preview). */
const ATTACHMENT_FIELDS: Fields<StoredAttachment> = {
  id: is,
  name: is,
  mediaType: is,
  size: is,
  width: is,
  height: is,
  placeholder: is,
  state: is,
  hasPreview: is,
};
const ATTACHMENT_KEYS = keysOf(ATTACHMENT_FIELDS);

function sameAttachments(
  a: readonly StoredAttachment[] | undefined,
  b: readonly StoredAttachment[] | undefined,
): boolean {
  if (a === b) return true;
  if (a === undefined || b === undefined) return false;
  if (a.length !== b.length) return false;
  for (const [index, file] of a.entries()) {
    const other = b[index];
    if (other === undefined || !sameFields(ATTACHMENT_FIELDS, ATTACHMENT_KEYS, file, other))
      return false;
  }
  return true;
}

/** M5: a call card, every field (what the row draws: kind, outcome, start, duration). */
const CALL_FIELDS: Fields<StoredCallCard> = {
  callId: is,
  kind: is,
  outcome: is,
  startedAt: is,
  durationSeconds: is,
};
const CALL_KEYS = keysOf(CALL_FIELDS);

function sameCallCard(a: StoredCallCard | undefined, b: StoredCallCard | undefined): boolean {
  if (a === b) return true;
  if (a === undefined || b === undefined) return false;
  return sameFields(CALL_FIELDS, CALL_KEYS, a, b);
}

function sameMentions(a: MessageMentions | undefined, b: MessageMentions | undefined): boolean {
  if (a === b) return true;
  if (a === undefined || b === undefined) return false;
  return a.everyone === b.everyone && sameItems(a.userIds, b.userIds);
}

function sameReactions(
  a: readonly ReactionGroup[] | undefined,
  b: readonly ReactionGroup[] | undefined,
): boolean {
  if (a === b) return true;
  if (a === undefined || b === undefined) return false;
  if (a.length !== b.length) return false;
  for (const [index, group] of a.entries()) {
    const other = b[index];
    if (other?.emoji !== group.emoji || other.count !== group.count) return false;
    if (!sameItems(group.userIds, other.userIds)) return false;
  }
  return true;
}

/** The stored state, field by field (the identity and rev first: they differ most often). */
const STORED_FIELDS: Fields<StoredMessage> = {
  id: is,
  rev: is,
  seq: is,
  conversationId: is,
  senderId: is,
  clientMsgId: is,
  body: is,
  metadata: is,
  createdAt: is,
  deletedAt: is,
  parentId: is,
  kind: is,
  editedAt: is,
  mentions: sameMentions,
  reactions: sameReactions,
  deletedByModerator: is,
  attachments: sameAttachments,
  call: sameCallCard,
};
const STORED_KEYS = keysOf(STORED_FIELDS);

function sameStored(a: StoredMessage | undefined, b: StoredMessage | undefined): boolean {
  if (a === b) return true;
  if (a === undefined || b === undefined) return false;
  return sameFields(STORED_FIELDS, STORED_KEYS, a, b);
}

const VIEW_FIELDS: Fields<MessageView> = {
  stored: sameStored,
  id: is,
  seq: is,
  conversationId: is,
  clientMsgId: is,
  displayBody: is,
  displayMentions: sameMentions,
  displayReactions: sameReactions,
  myReactions: (a, b) => {
    if (a === b) return true;
    if (a.size !== b.size) return false;
    for (const [emoji, state] of a) if (b.get(emoji) !== state) return false;
    return true;
  },
  thread: (a, b) =>
    a === b ||
    (a?.replyCount === b?.replyCount &&
      a?.lastReplySeq === b?.lastReplySeq &&
      a?.lastReplyAt === b?.lastReplyAt),
  threadStale: is,
  attachments: sameAttachments,
  pending: sameItems,
  failed: is,
};
const VIEW_KEYS = keysOf(VIEW_FIELDS);

/**
 * The timeline window of one conversation (see {@link TimelineSnapshot} for the contract a
 * virtualized list relies on). Another conversation id starts a new window, at `options.start`.
 *
 * The windows of the conversations opened last stay in memory when the hook lets them go
 * (`keptTimelines.ts`, at most 50 per client): one that opens at the newest
 * messages again, while nothing of its conversation changed, is placed there from its own rows
 * and has them in its first snapshot. A kept window holds no subscription and does no work.
 */
export function useTimeline(conversationId: string, options: TimelineOptions = {}): Timeline {
  const client = useChatClient();
  const id = normalizeId(conversationId);
  const pageSize = options.pageSize ?? DEFAULT_PAGE_SIZE;
  const maxEntries = options.maxEntries ?? DEFAULT_MAX_ENTRIES;
  const readable = options.readable ?? true;
  const start = options.start ?? LATEST;
  const timeline = useMemo(
    () =>
      // A conversation opened a moment ago, unchanged since, opens from its kept window (its rows
      // are in the first commit); anything else is placed from the store.
      (start.at === 'latest'
        ? takeLatest(keptTimelinesOf(client), id, pageSize, maxEntries)
        : undefined) ?? new TimelineWindow(client, id, pageSize, start, maxEntries),
    // `start` is read when the window is created only (see TimelineOptions).
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [client, id, pageSize, maxEntries],
  );
  useEffect(() => {
    const kept = keptTimelinesOf<TimelineWindow>(client);
    unkeep(kept, timeline);
    timeline.start();
    return () => {
      timeline.stop();
      keepStopped(kept, timeline);
    };
  }, [client, timeline]);
  useEffect(() => {
    timeline.setReadable(readable);
  }, [timeline, readable]);
  const snapshot = useSyncExternalStore(timeline.subscribe, timeline.getSnapshot);
  return useMemo(
    () => ({
      ...snapshot,
      loadOlder: timeline.loadOlder,
      loadNewer: timeline.loadNewer,
      jumpTo: timeline.jumpTo,
      showLatest: timeline.showLatest,
      markSeen: timeline.markSeen,
      setVisibleRange: timeline.setVisibleRange,
      listState: listStateOf(timeline),
    }),
    [snapshot, timeline],
  );
}
