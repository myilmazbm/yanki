import type { Ack, ServerFrame, Welcome } from '@yanki/protocol/v1';
import { DeliveryPath, MessageKind, PresenceStatus } from '@yanki/protocol/v1';
import type { ChatApi } from '../api/client.js';
import { isYankiApiError } from '../api/errors.js';
import { messageFromProto } from '../api/message.js';
import type { TeamsApi } from '../api/teams.js';
import type {
  ChangesPage,
  ChatMessageRecord,
  HistoryQuery,
  MessagePage,
  MyReactionsByMessage,
  SyncConversation,
  SyncResult,
  Team,
  ThreadPage,
} from '../api/types.js';
import { createEmitter } from '../events.js';
import type { EventSubscriber } from '../events.js';
import type { Logger } from '../logger.js';
import { noopLogger } from '../logger.js';
import { ACTIVITY_LOG_LIMIT, MAX_DETACHED_RANGES } from '../storage/Storage.js';
import type {
  ActivityKind,
  DetachedRange,
  MessageQuery,
  OutboxEntry,
  Storage,
  StoredActivity,
  StoredConversation,
  StoredMessage,
  StoredMessageLocal,
  StoredOperation,
  ValueSpan,
} from '../storage/Storage.js';
import { systemTimerHost } from '../time.js';
import type { TimerHost } from '../time.js';
import type { ResumeCursors } from '../ws/types.js';
import type { Cursor } from './cursor.js';
import { applyRange, applyValue, cursorOf, raiseTo } from './cursor.js';
import { FEATURE_LEVEL_M3, FEATURE_LEVEL_M5 } from './featureLevel.js';
import {
  completeSetFacts,
  insertSeq,
  mergeFacts,
  mergeThreadBase,
  sameMessage,
  silentFacts,
  storedForm,
} from './rules.js';
import { OneShotTimer } from './timer.js';
import { Transaction } from './transaction.js';

/**
 * Timing and size knobs of the sync engine. The defaults are the protocol's numbers
 * (docs/protocol.md "İstemcinin imleçleri", "Uzlaşma ve jitter", "İpuçları (M3)").
 */
export interface SyncTuning {
  /** A hole not closed by the live path or a replay within this time is filled over HTTP. */
  holeGraceMs: number;
  /** A seq hole larger than this skips the history frontier instead of paging through it. */
  skipThreshold: bigint;
  /** `limit` of the HTTP pages the engine reads. */
  pageLimit: number;
  resyncJitterMs: number;
  reconnectSyncJitterMs: number;
  /** Also the window of a `ConversationUpdated` hint's `/sync` ("İpuçları (M3)"). */
  membershipSyncJitterMs: number;
  /** The window of a `TeamUpdated` hint's `GET /api/v1/teams` (P5: 10 s). */
  teamsJitterMs: number;
  periodicSyncMinMs: number;
  periodicSyncMaxMs: number;
  /** Conversations filled over HTTP at the same time. */
  maxConcurrentFills: number;
  /** Retry of a failed `/sync` or fill: first delay, doubling up to the maximum, ±20 %; after a 429 never before its `retryAfterMs`. */
  retryInitialMs: number;
  retryMaxMs: number;
  /** A replay that never completes stops holding back the hole fills after this time. */
  replayGateMs: number;
  /** Frames applied in one storage write at most. */
  maxFramesPerWrite: number;
  /** Conversations in one `Hello`'s resume cursors. */
  maxResumeConversations: number;
}

export const DEFAULT_SYNC_TUNING: Readonly<SyncTuning> = {
  holeGraceMs: 1_000,
  skipThreshold: 500n,
  pageLimit: 100,
  resyncJitterMs: 1_000,
  reconnectSyncJitterMs: 8_000,
  membershipSyncJitterMs: 2_000,
  teamsJitterMs: 10_000,
  periodicSyncMinMs: 9 * 60_000,
  periodicSyncMaxMs: 11 * 60_000,
  maxConcurrentFills: 4,
  retryInitialMs: 1_000,
  retryMaxMs: 60_000,
  replayGateMs: 30_000,
  maxFramesPerWrite: 256,
  maxResumeConversations: 50,
};

/** Reads of an acknowledged history message before its entry goes back to the outbox. */
const ACK_READ_ATTEMPTS = 3;

export interface SyncEngineOptions {
  storage: Storage;
  api: ChatApi;
  /** M3: the team calls (`GET /api/v1/teams` with every `/sync` and on `TeamUpdated`). */
  teamsApi?: TeamsApi;
  /** M3: the effective feature level (P19 g); the M3 reads run only at level 3. Default 0. */
  featureLevel?: () => number;
  timers?: TimerHost;
  random?: () => number;
  logger?: Logger;
  tuning?: Partial<SyncTuning>;
}

/** What one committed write changed. */
export interface SyncChange {
  /** Conversations whose row changed (created, updated or removed). */
  conversations: readonly string[];
  /**
   * Conversations whose messages, or any view of them (thread bases, "my reaction" facts, the
   * operation queue's layer), changed.
   */
  messages: readonly string[];
  /** Conversations that are gone (no longer a member, or reset). */
  removed: readonly string[];
}

export interface PresenceChange {
  userId: string;
  online: boolean;
}

export interface SyncEngineEvents extends Record<string, unknown[]> {
  changed: [change: SyncChange];
  /** Outbox entries whose message is now in the store (Ack or the own event); they are gone. */
  outboxResolved: [clientMsgIds: readonly string[]];
  /** The committed operations changed (queued, rewritten, acknowledged, failed or done). */
  operations: [];
  /** The Activity log grew (docs/m3-plan.md P19 h). */
  activity: [];
  /**
   * The server's store went back or was replaced (`/sync` named another `lineage`): every held
   * conversation was dropped and starts over from that `/sync`. The queued sends stay. Emitted
   * before that write's `changed`: a listener lets go of old positions before it sees the new rows.
   */
  restored: [];
  /** `GET /api/v1/teams` answered. */
  teams: [teams: readonly Team[]];
  /** The store was cleared because another user signed in on this device. */
  reset: [];
  /** A `/sync` answered and its response is committed: the conversation list is the server's. */
  synced: [];
  typing: [conversationId: string, userId: string];
  presence: [entries: readonly PresenceChange[]];
  /** A storage write or an HTTP call failed; the engine recovers by itself. */
  error: [error: unknown];
  /**
   * A `/sync` row showed the server's read cursor below the local one, which was already ahead
   * when the request left: a `MarkRead` was lost (a crash or a dropped connection between the
   * local write and the Ack). The chat client sends `seq`, the local cursor, again ("Okundu").
   */
  readBehind: [conversationId: string, seq: bigint];
}

/** The cursors of a conversation when a `/sync` request left (rule 5 and removal need it). */
interface SyncSnapshotRow {
  seq: bigint;
  rev: bigint;
  lastSeq: bigint;
  lastRev: bigint;
  /** The local read cursor: a row below it shows a read the server never got. */
  lastReadSeq: bigint;
}

type SyncSnapshot = ReadonlyMap<string, SyncSnapshotRow>;

/** A connection's resume cursors (the Hello's `since`/`sinceRev`), trimmed by what voids them. */
interface ConnectionResume {
  since: Map<string, bigint>;
  sinceRev: Map<string, bigint>;
}

/** A received frame; `resume` is the cursors of the connection that delivered it. */
interface FrameTask {
  frame: ServerFrame;
  at: number;
  resume: ConnectionResume;
}

type Task =
  | ({ kind: 'frame' } & FrameTask)
  | {
      kind: 'op';
      run: (tx: Transaction) => Promise<void> | void;
      settle: (error?: unknown) => void;
    };

interface FillState {
  timer: OneShotTimer;
  running: boolean;
  again: boolean;
  attempt: number;
}

/** Which page `loadAround` reads (P19 f). */
export type AroundDirection = 'around' | 'older' | 'newer';

/** What a `loadAround` left in the store. */
export interface AroundResult {
  range?: ValueSpan;
  hasOlder: boolean;
  hasNewer: boolean;
}

/**
 * The held messages above the read cursor that the unread count leaves out ("Okunmamış sayısı
 * (istemci)": replies and the user's own), kept in memory and rebuilt on open.
 */
interface UnreadIndex {
  replies: Set<bigint>;
  own: Set<bigint>;
}

const OWNER_KEY = 'yanki.sync.owner';
/** The `lineage` of the `/sync` the store last followed (docs/protocol.md, watermark rule 6). */
const LINEAGE_KEY = 'yanki.sync.lineage';
/** Rows `pruneStub` and the unread index read per page (well inside every adapter's range). */
const PRUNE_PAGE = 1_000;
/** Replies read to decide whether the user has a reply in a thread (an Activity item). */
const OWN_REPLY_SCAN = 500;
/** Roots remembered per conversation for the Activity rule's "my thread" (P19 h). */
const MY_THREADS_PER_CONVERSATION = 5_000;

function maxBig(a: bigint, b: bigint): bigint {
  return a > b ? a : b;
}

function minBig(a: bigint, b: bigint): bigint {
  return a < b ? a : b;
}

/** Conversations a batch of frames touches. */
function frameConversations(frames: readonly { frame: ServerFrame }[]): Set<string> {
  const ids = new Set<string>();
  for (const { frame } of frames) {
    const body = frame.body;
    if (body.case === 'messageAppended' || body.case === 'messageChanged') {
      if (body.value.message !== undefined)
        ids.add(body.value.message.conversationId.toLowerCase());
    } else if (
      body.case === 'readUpdated' ||
      body.case === 'membershipChanged' ||
      body.case === 'ownReactionsUpdated'
    ) {
      ids.add(body.value.conversationId.toLowerCase());
    } else if (body.case === 'replayComplete') {
      for (const cursor of body.value.cursors) ids.add(cursor.conversationId.toLowerCase());
    }
  }
  return ids;
}

/** A write asked of a disposed engine (after `ChatClient.stop` or `shutdown`); nothing was written. */
class SyncEngineDisposedError extends Error {
  override readonly name = 'SyncEngineDisposedError';
  constructor() {
    super('the sync engine is disposed');
  }
}

function seqCursor(c: StoredConversation): Cursor {
  return cursorOf(c.seqWatermark, c.seqApplied);
}

function revCursor(c: StoredConversation): Cursor {
  return cursorOf(c.revWatermark, c.revApplied);
}

function setSeqCursor(c: StoredConversation, cursor: Cursor): void {
  c.seqWatermark = cursor.watermark;
  c.seqApplied = cursor.applied.map((span) => ({ from: span.from, to: span.to }));
}

function setRevCursor(c: StoredConversation, cursor: Cursor): void {
  c.revWatermark = cursor.watermark;
  c.revApplied = cursor.applied.map((span) => ({ from: span.from, to: span.to }));
}

/** Raise the history frontier; the watermark never stays below it (rule 3). */
function raiseFrontier(c: StoredConversation, frontier: bigint): void {
  if (frontier <= c.historyFrontier) return;
  c.historyFrontier = frontier;
  setSeqCursor(c, raiseTo(seqCursor(c), frontier));
}

/** The mention base `(B, Bs)` (docs/protocol.md "Mention ve sayaçlar (T4)"); absent = `(0, 0)`. */
function baseSeq(c: StoredConversation): bigint {
  return c.mentionBase?.seq ?? 0n;
}

/**
 * Move the mention base to `(count, seq)` when `seq` is beyond it. On an equal `seq` the reset
 * point wins (T4; docs/m3-plan.md P20 bd): a `/sync` row read before the reset brings the old
 * count back no more, one read after it carries 0 anyway. A reset point is `(0, r)` with the read
 * cursor at `r` or beyond (both of its sources move the cursor there), so a base of that shape is
 * kept against a `/sync` row of the same `seq`; any other base gives way to the newer row (a row
 * of a node below level 3 lacks `mentionCount` and reads as 0 without being a reset).
 */
function setMentionBase(
  c: StoredConversation,
  count: number,
  seq: bigint,
  source: 'sync' | 'reset',
): void {
  const current = c.mentionBase;
  if (current !== undefined) {
    if (seq < current.seq) return;
    if (seq === current.seq) {
      const resetHeld = current.count === 0 && c.lastReadSeq >= seq;
      if (current.count !== count && (source === 'reset' || !resetHeld)) {
        c.mentionBase = { count, seq };
      }
      return;
    }
  }
  c.mentionBase = { count, seq };
  const marks = c.mentionSeqs?.filter((s) => s > seq);
  if (marks === undefined || marks.length === 0) delete c.mentionSeqs;
  else c.mentionSeqs = marks;
}

/** A fresh row from `/sync`: nothing held, so `H = W = lastSeq` and `Wr = lastRev` (rule 2). */
function rowFromSync(row: SyncConversation, now: number): StoredConversation {
  const c: StoredConversation = {
    id: row.id,
    synced: true,
    type: row.type,
    role: row.role,
    lastSeq: row.lastSeq,
    lastRev: row.lastRev,
    lastReadSeq: row.lastReadSeq,
    visibleFromSeq: row.visibleFromSeq,
    membersRev: row.membersRev,
    historyFrontier: row.lastSeq,
    seqWatermark: row.lastSeq,
    revWatermark: row.lastRev,
    seqApplied: [],
    revApplied: [],
    membersStale: false,
    heldSince: now,
  };
  copyServerFields(c, row);
  return c;
}

const M3_ROW_FIELDS = [
  'teamId',
  'visibility',
  'general',
  'topic',
  'archived',
  'mentionCount',
  'lastEveryoneSeq',
  'muted',
  'notifyLevel',
  // M4 (T16): the join moment; absent from a node below level 4.
  'joinedAt',
] as const;

function copyServerFields(c: StoredConversation, row: SyncConversation): void {
  c.type = row.type;
  c.role = row.role;
  if (row.title === undefined) delete c.title;
  else c.title = row.title;
  if (row.dmPeerId === undefined) delete c.dmPeerId;
  else c.dmPeerId = row.dmPeerId;
  if (row.lastMessageAt !== undefined && row.lastMessageAt > (c.lastMessageAt ?? 0)) {
    c.lastMessageAt = row.lastMessageAt;
  }
  // The M3 fields: absent is the "Yoksa" value ("HTTP API (M3)"), so an absent one is removed.
  const target = c as unknown as Record<string, unknown>;
  for (const key of M3_ROW_FIELDS) {
    const value = row[key];
    if (value === undefined) Reflect.deleteProperty(target, key);
    else target[key] = value;
  }
  // The row is a mention base at its lastSeq (equal: a reset point there wins, T4).
  setMentionBase(c, row.mentionCount ?? 0, row.lastSeq, 'sync');
}

/** Insert a range into a sorted list, merging the ones it touches (`a.to + 1 ≥ b.from`). */
function addRange(ranges: readonly DetachedRange[], range: DetachedRange): DetachedRange[] {
  let merged = { ...range };
  const out: DetachedRange[] = [];
  for (const r of ranges) {
    if (r.to + 1n >= merged.from && merged.to + 1n >= r.from) {
      merged = {
        from: minBig(r.from, merged.from),
        to: maxBig(r.to, merged.to),
        usedAt: Math.max(r.usedAt, merged.usedAt),
      };
    } else {
      out.push(r);
    }
  }
  out.push(merged);
  return out.sort((a, b) => (a.from < b.from ? -1 : a.from > b.from ? 1 : 0));
}

/**
 * The single write path of the client (docs/client-core.md "Sync motoru").
 *
 * Every state change — a WebSocket event, an HTTP page, an `Ack`, an outbox or operation change
 * — is a task in one FIFO queue. A task computes its effect against a {@link Transaction} and the
 * result is committed with ONE atomic storage write; the in-memory mirrors change only after that
 * write resolved. Consecutive frames are applied together in one write. HTTP calls never run
 * inside the queue, so a slow server cannot hold back the live events.
 *
 * Rules implemented here (docs/protocol.md): the contiguous watermarks with stored holes, the
 * rev rule (every `rev`-state field, M3 ones included), authoritative reads, the visibility
 * frontier, the skip of a large gap, resume and `ReplayComplete`, `ResyncRequired`, `/sync`
 * reconciliation with jitter and coalescing, removal of conversations the user left, the
 * server-went-backwards reset (rules 5 and 6); M3: the thread base merge (T1), "my reaction" facts, the
 * mention base and marks (T4), the operation queue's acks and layers (T14), detached ranges
 * (P19 f), the Activity log (P19 h) and the hints.
 */
export class SyncEngine implements EventSubscriber<SyncEngineEvents> {
  private readonly storage: Storage;
  private readonly api: ChatApi;
  private readonly teamsApi: TeamsApi | undefined;
  private readonly level: () => number;
  private readonly timers: TimerHost;
  private readonly random: () => number;
  private readonly logger: Logger;
  private readonly tuning: SyncTuning;
  private readonly emitter = createEmitter<SyncEngineEvents>();

  /** Committed conversations: the store as of the last resolved write. */
  private readonly mirror = new Map<string, StoredConversation>();
  /** `clientMsgId → conversationId` of the committed outbox. */
  private readonly outboxIndex = new Map<string, string>();
  /**
   * `clientMsgId → message id` of own messages stored while their send's outbox entry remains (a
   * page or a fill brought the message before its Ack): an operation queued on that
   * `clientMsgId` afterwards is named at once (rule 3), so it cannot fall behind a later one
   * queued on the id.
   */
  private readonly storedSends = new Map<string, string>();
  /** Committed operations by `opId`. */
  private readonly operationMirror = new Map<string, StoredOperation>();
  private readonly unreadIndex = new Map<string, UnreadIndex>();
  /**
   * The Activity rule's "my thread" (P19 h), per conversation: `rootId → true` when the root is
   * the user's or a reply of the user's to it is held; `false` when a scan found none. Every
   * message this engine stores passes {@link commit}, which records the user's own ones, so a
   * `false` stays true until then.
   */
  private readonly myThreads = new Map<string, Map<string, boolean>>();
  /**
   * `lastSeq` of each conversation when the store was opened (or when its held messages were
   * evicted): a root above it can have no reply held from before, so without a recorded own
   * reply it is not "my thread" and needs no scan. Absent: every held message passed commit.
   */
  private readonly heldBefore = new Map<string, bigint>();
  private activityOrder = 1;
  /**
   * The Activity items of replies (`parentId`) by message id, as committed (P20 (hc)): read once
   * after open ({@link loadReplyItems}), then kept in step by {@link commit}.
   */
  private readonly replyItems = new Map<string, StoredActivity>();
  /**
   * {@link replyItems}' read: running or answered; `undefined` before it or after it failed (the
   * next mark or "seen" starts it again). A read made for another user (the store was reset since)
   * lands nowhere.
   */
  private replyLoad: Promise<void> | undefined;
  /** {@link replyLoad} has answered: a pass looks at {@link replyItems} without waiting. */
  private replyItemsRead = false;
  /**
   * Ranges this device's own sends passed before {@link replyLoad} answered (P20 (hd) (a)): the
   * log's items there are marked when it answers, in an op of their own, not in the send's write.
   */
  private passesBeforeRead: { conversationId: string; from: bigint; to: bigint }[] = [];
  /**
   * Replies the user saw on this device in this session (the thread panel drew them, or their
   * Activity item was opened): this device's read report passing one sets no "passed unseen"
   * mark. Memory only (an id per reply drawn): after a reload a reply seen before may be marked
   * (accepted).
   */
  private readonly seenReplies = new Set<string>();
  private userId: string | null = null;
  private opened = false;
  private disposed = false;

  private readonly tasks: Task[] = [];
  private draining = false;
  /** {@link flush} callers waiting for the queue to drain. */
  private readonly drained: (() => void)[] = [];

  // Resume
  private lastResume: ConnectionResume | null = null;
  /** Replaced, never reused, on every Welcome: a queued frame keeps its own connection's object. */
  private connectionResume: ConnectionResume = {
    since: new Map(),
    sinceRev: new Map(),
  };
  private readonly replaying = new Set<string>();
  /** This connection's `ReplayComplete` has been received (queued, maybe not yet applied). */
  private replayCompleteSeen = false;
  private readonly replayGateTimer: OneShotTimer;
  private connected = false;
  private opens = 0;
  /** {@link opens} when the latest `/sync` applied had left. */
  private syncedOpens = 0;

  // Reconciliation
  private readonly syncTimer: OneShotTimer;
  private syncDeadline = Number.POSITIVE_INFINITY;
  private syncInFlight = false;
  private syncPendingDeadline: number | null = null;
  private syncScope: Set<string> | 'full' = new Set();
  private syncFailures = 0;
  /** Outbox entries whose conversation the last `/sync` applied did not list (`clientMsgId`s). */
  private unlistedSends: ReadonlySet<string> = new Set();
  /**
   * After a `429` of `/sync` or of a fill, neither starts before this time (`timers.now()`; the
   * later pages of a fill that already runs are not held back): the
   * answer's `retryAfterMs` is a floor under the engine's own backoff (docs/protocol.md
   * "Akış denetimi"; the server's catch-up admission counts both routes of a user together).
   */
  private catchUpNotBefore = 0;
  private readonly periodicTimer: OneShotTimer;
  private readonly syncWaiters: ((ok: boolean) => void)[] = [];

  // Teams (M3)
  private teamList: readonly Team[] = [];
  private readonly teamsTimer: OneShotTimer;
  private teamsDeadline = Number.POSITIVE_INFINITY;
  private teamsInFlight: Promise<void> | null = null;
  private teamsAgain = false;

  // Hole fills
  private readonly fills = new Map<string, FillState>();
  private activeFills = 0;
  private readonly fillQueue: (() => void)[] = [];

  constructor(options: SyncEngineOptions) {
    this.storage = options.storage;
    this.api = options.api;
    this.teamsApi = options.teamsApi;
    this.level = options.featureLevel ?? ((): number => 0);
    this.timers = options.timers ?? systemTimerHost;
    this.random = options.random ?? ((): number => Math.random());
    this.logger = options.logger ?? noopLogger;
    this.tuning = { ...DEFAULT_SYNC_TUNING, ...options.tuning };
    this.replayGateTimer = new OneShotTimer(this.timers);
    this.syncTimer = new OneShotTimer(this.timers);
    this.periodicTimer = new OneShotTimer(this.timers);
    this.teamsTimer = new OneShotTimer(this.timers);
  }

  on: EventSubscriber<SyncEngineEvents>['on'] = (event, listener) =>
    this.emitter.on(event, listener);
  once: EventSubscriber<SyncEngineEvents>['once'] = (event, listener) =>
    this.emitter.once(event, listener);
  off: EventSubscriber<SyncEngineEvents>['off'] = (event, listener) => {
    this.emitter.off(event, listener);
  };
  listenerCount: EventSubscriber<SyncEngineEvents>['listenerCount'] = (event) =>
    this.emitter.listenerCount(event);

  // ---------------------------------------------------------------------------------------
  // Lifecycle
  // ---------------------------------------------------------------------------------------

  /**
   * Load the committed state. Returns the outbox, for the outbox to resume from.
   *
   * `userId` is the signed-in user (the session's `userId`): a store that belongs to another
   * user is cleared here, before anything of it is loaded into the mirror or the outbox, shown or
   * sent. The check after `Welcome` remains as a backstop.
   */
  async open(userId: string): Promise<OutboxEntry[]> {
    await this.storage.open();
    const id = userId.toLowerCase();
    await this.claimStore(id);
    this.userId = id;
    const [conversations, outbox, operations, newest] = await Promise.all([
      this.storage.listConversations(),
      this.storage.listOutbox(),
      this.storage.listOperations(),
      this.storage.listActivity({ limit: 1 }),
    ]);
    this.mirror.clear();
    for (const conversation of conversations) this.mirror.set(conversation.id, conversation);
    this.outboxIndex.clear();
    for (const entry of outbox) this.outboxIndex.set(entry.clientMsgId, entry.conversationId);
    this.storedSends.clear();
    // A store written before P20 (be) may hold operations in the `failed` state, which is no
    // longer written: they are no pending layer and nothing would ever remove them.
    const stale = operations.filter((op) => op.state === 'failed').map((op) => op.opId);
    if (stale.length > 0) await this.storage.write({ deleteOperations: stale });
    this.operationMirror.clear();
    for (const operation of operations) {
      if (operation.state !== 'failed') this.operationMirror.set(operation.opId, operation);
    }
    this.activityOrder = (newest[0]?.order ?? 0) + 1;
    this.unreadIndex.clear();
    this.myThreads.clear();
    this.heldBefore.clear();
    for (const c of conversations) this.heldBefore.set(c.id, c.lastSeq);
    this.opened = true;
    this.emitSafe('changed', { conversations: [...this.mirror.keys()], messages: [], removed: [] });
    void this.buildUnreadIndex(conversations);
    void this.loadReplyItems();
    return outbox;
  }

  /**
   * Read the reply items of the Activity log in the background, not on the open's path (a failed
   * read is made again by the next mark or "seen"). Returns the read (never rejects).
   */
  private loadReplyItems(): Promise<void> {
    const user = this.userId;
    return (this.replyLoad = this.storage.listActivity({ limit: ACTIVITY_LOG_LIMIT }).then(
      (items) => {
        this.replyItemsRead = true;
        // The store was reset for another user since the read started: another store's items
        // (the cleared store has none; its new items come through commit).
        if (user !== this.userId) return;
        for (const item of items) {
          // A commit since the read holds the newer state.
          if (item.parentId !== undefined && !this.replyItems.has(item.messageId))
            this.replyItems.set(item.messageId, item);
        }
        this.emitSafe('activity');
        // Own sends that passed the log's items while it was read: their marks now.
        const passes = this.passesBeforeRead;
        this.passesBeforeRead = [];
        if (passes.length > 0)
          void this.enqueueOp(async (tx) => {
            for (const { conversationId, from, to } of passes)
              if (tx.peek(conversationId) !== undefined)
                await this.markUnseen(tx, conversationId, from, to);
          }).catch(() => undefined);
        // Seen while the read ran: the marks found go now.
        this.noteRepliesSeen([...this.seenReplies]);
      },
      () => {
        this.replyLoad = undefined;
      },
    ));
  }

  /**
   * Thread roots with a reply whose Activity item is marked "passed unseen" (P20 (hc)), each with
   * the strongest kind among those replies (a mention, then everyone, then a reply).
   */
  unseenThreads(): Map<string, ActivityKind> {
    const roots = new Map<string, ActivityKind>();
    for (const item of this.replyItems.values()) {
      const root = item.parentId;
      if (item.unseen !== true || root === undefined) continue;
      const kind = roots.get(root);
      // Strongest first: a mention, then everyone, then a reply.
      if (kind === undefined || kind === 'threadReply' || item.kind === 'mention')
        roots.set(root, item.kind);
    }
    return roots;
  }

  /**
   * The user saw these replies on this device (P20 (hc)): the thread panel drew them, or their
   * Activity item was opened. Their "passed unseen" marks go; a later read report passing them
   * sets none in this session.
   */
  noteRepliesSeen(messageIds: readonly string[]): void {
    for (const id of messageIds) this.seenReplies.add(id);
    // Stored marks are known only once the log is read: the read's answer (also one made again
    // by the next read report after a failure) clears what was seen meanwhile. The marks are
    // looked at in an op of the queue: a mark in a write queued or running now is committed by
    // then (an op without a mark writes nothing: its commit is empty).
    void this.enqueueOp((tx) => {
      for (const id of messageIds) {
        const item = this.replyItems.get(id);
        if (item?.unseen === true) tx.putActivity({ ...item, unseen: false });
      }
    }).catch(() => undefined);
  }

  /** Stop every timer. The store is left as committed. */
  dispose(): void {
    this.disposed = true;
    this.connected = false;
    this.syncTimer.clear();
    this.periodicTimer.clear();
    this.replayGateTimer.clear();
    this.teamsTimer.clear();
    for (const state of this.fills.values()) state.timer.clear();
    this.fills.clear();
    for (const waiter of this.syncWaiters.splice(0)) waiter(false);
  }

  /**
   * Resolves once the task queue is empty and no write is in flight. After {@link dispose} no new
   * task is accepted, so it then resolves once what was queued before is committed (or failed).
   * `ChatClient.shutdown` uses it.
   */
  flush(): Promise<void> {
    if (!this.draining && this.tasks.length === 0) return Promise.resolve();
    return new Promise<void>((resolve) => {
      this.drained.push(resolve);
    });
  }

  /** The signed-in user, once the store is open (`open`), as confirmed by every `Welcome`. */
  get currentUserId(): string | null {
    return this.userId;
  }

  /** A committed conversation. */
  conversation(id: string): StoredConversation | undefined {
    return this.mirror.get(id);
  }

  /** Every committed conversation. */
  conversations(): StoredConversation[] {
    return [...this.mirror.values()];
  }

  /** Every committed operation, queue order. */
  operations(): StoredOperation[] {
    return [...this.operationMirror.values()].sort((a, b) => a.order - b.order);
  }

  /** The caller's teams as last read (`GET /api/v1/teams`); empty before the first read. */
  get teams(): readonly Team[] {
    return this.teamList;
  }

  listMessages(conversationId: string, query: MessageQuery): Promise<StoredMessage[]> {
    return this.storage.listMessages(conversationId, query);
  }

  listThread(
    conversationId: string,
    rootId: string,
    query: MessageQuery,
  ): Promise<StoredMessage[]> {
    return this.storage.listThread(conversationId, rootId, query);
  }

  getMessages(ids: readonly string[]): Promise<(StoredMessage | undefined)[]> {
    return this.storage.getMessages(ids);
  }

  getMessageLocals(ids: readonly string[]): Promise<(StoredMessageLocal | undefined)[]> {
    return this.storage.getMessageLocals(ids);
  }

  listActivity(query: { beforeOrder?: number; limit: number }): Promise<StoredActivity[]> {
    return this.storage.listActivity(query);
  }

  /**
   * The held messages of `(after, to]` that the client's unread count leaves out: thread replies
   * and the user's own messages ("Okunmamış sayısı (istemci)"). Only messages held in the
   * contiguous window (`H < seq ≤ W`) count (P19 f, P20 bf): one held only in a detached range, or
   * only through a thread page outside the window, changes nothing a user sees, and neither does
   * its eviction. `own` tells whether the message at a `seq` is held and the user's (the
   * everyone indicator's exception, T4).
   */
  unreadExclusions(conversationId: string, after: bigint, to: bigint): number {
    const index = this.unreadIndex.get(conversationId);
    if (index === undefined) return 0;
    const c = this.mirror.get(conversationId);
    const low = c === undefined ? after : maxBig(after, c.historyFrontier);
    const high = c === undefined ? to : minBig(to, c.seqWatermark);
    let count = 0;
    const seen = new Set<bigint>();
    for (const set of [index.replies, index.own]) {
      for (const seq of set) {
        // Below the read cursor nothing is counted any more.
        if (seq <= after) set.delete(seq);
        else if (seq > low && seq <= high && !seen.has(seq)) {
          seen.add(seq);
          count += 1;
        }
      }
    }
    return count;
  }

  /** A `/sync` that left on the open connection has been applied: the line of history is known. */
  get syncedSinceOpen(): boolean {
    return this.connected && this.syncedOpens === this.opens;
  }

  isOwnSeq(conversationId: string, seq: bigint): boolean {
    return this.unreadIndex.get(conversationId)?.own.has(seq) ?? false;
  }

  /**
   * True when nothing is queued, no `/sync` is running or due, and no hole fill is running or
   * armed. The periodic reconciliation does not count. For tests and probes.
   */
  get idle(): boolean {
    if (this.draining || this.tasks.length > 0 || this.syncInFlight) return false;
    if (this.syncTimer.armed) return false;
    for (const state of this.fills.values()) {
      if (state.running || state.timer.armed) return false;
    }
    return true;
  }

  /**
   * The resume cursors of the next `Hello`: the 50 conversations that received a message most
   * recently (newest first; never-received last; ties by id), their `W` and `Wr`
   * (docs/protocol.md "Yeniden bağlanma ve resume"). Stubs claim nothing and are not listed.
   */
  resume(): ResumeCursors {
    const rows = [...this.mirror.values()]
      .filter((c) => c.synced)
      .sort((a, b) => {
        const ta = a.lastReceivedAt ?? Number.NEGATIVE_INFINITY;
        const tb = b.lastReceivedAt ?? Number.NEGATIVE_INFINITY;
        if (ta !== tb) return tb - ta;
        return a.id < b.id ? -1 : a.id > b.id ? 1 : 0;
      })
      .slice(0, this.tuning.maxResumeConversations);
    const since = new Map<string, bigint>();
    const sinceRev = new Map<string, bigint>();
    for (const c of rows) {
      since.set(c.id, c.seqWatermark);
      sinceRev.set(c.id, c.revWatermark);
    }
    this.lastResume = { since, sinceRev };
    return { since: Object.fromEntries(since), sinceRev: Object.fromEntries(sinceRev) };
  }

  /**
   * A `Welcome` arrived. Resolves once the store belongs to this user (a different user's store
   * is cleared first), so nothing of another user is ever sent on this session.
   */
  async handleOpen(welcome: Welcome): Promise<void> {
    const userId = welcome.userId.toLowerCase();
    this.connected = true;
    this.opens += 1;
    this.connectionResume = this.lastResume ?? { since: new Map(), sinceRev: new Map() };
    this.lastResume = null;
    this.replayCompleteSeen = false;
    this.replaying.clear();
    for (const id of this.connectionResume.since.keys()) this.replaying.add(id);
    for (const id of this.connectionResume.sinceRev.keys()) this.replaying.add(id);
    this.replayGateTimer.clear();
    if (this.replaying.size > 0) {
      this.replayGateTimer.arm(this.tuning.replayGateMs, () => {
        this.endReplay();
      });
    }

    await this.enqueueOp(async () => {
      if (await this.claimStore(userId)) {
        this.mirror.clear();
        this.outboxIndex.clear();
        this.storedSends.clear();
        this.operationMirror.clear();
        this.unreadIndex.clear();
        this.myThreads.clear();
        this.heldBefore.clear();
        this.replyItems.clear();
        this.seenReplies.clear();
        this.passesBeforeRead = [];
        this.emitSafe('reset');
      }
      this.userId = userId;
    });
    // docs/protocol.md "Uzlaşma ve jitter": at once on the first connection, spread over a
    // jitter window after a reconnect.
    const cold = this.opens === 1;
    this.requestSync(cold ? 0 : this.random() * this.tuning.reconnectSyncJitterMs);
  }

  /**
   * Make the store this user's. Returns true when it held another user's rows and was cleared.
   *
   * Clear first, record the new owner afterwards: a crash in between leaves the old owner
   * recorded, so the next start clears again, and no instant exists at which the new owner is
   * recorded over the old user's rows. That holds across an operating-system crash too, because
   * the storage contract's durability is prefix-closed with `kv` included. `clear()` leaves the
   * key/value area (the session, the device id, this owner key) alone.
   */
  private async claimStore(userId: string): Promise<boolean> {
    const owner = await this.storage.kv.get(OWNER_KEY);
    const cleared = owner !== undefined && owner !== userId;
    if (cleared) {
      this.logger.info('the store belonged to another user; clearing it');
      await this.storage.clear();
    }
    if (owner !== userId) await this.storage.kv.set(OWNER_KEY, userId);
    return cleared;
  }

  /**
   * The replay of this connection no longer covers what the client holds for this conversation
   * (a frame batch failed to commit, or the conversation was reset or removed after its frames
   * were applied): its `ReplayComplete` cursor must not raise the watermarks.
   */
  private distrustReplay(id: string): void {
    this.connectionResume.since.delete(id);
    this.connectionResume.sinceRev.delete(id);
    this.lastResume?.since.delete(id);
    this.lastResume?.sinceRev.delete(id);
  }

  /** The connection closed; replays in progress are void. */
  handleDisconnect(): void {
    this.connected = false;
    this.endReplay();
    this.periodicTimer.clear();
  }

  /**
   * Route a server frame (the WebSocket client's `frame` event). A frame whose body this client
   * does not know is ignored silently (docs/protocol.md "Duyuru ve sürüm uyumu (T8)").
   */
  handleFrame(frame: ServerFrame): void {
    if (!this.opened || this.disposed) return;
    const body = frame.body;
    switch (body.case) {
      case 'messageAppended':
      case 'messageChanged':
      case 'readUpdated':
      case 'membershipChanged':
      case 'ownReactionsUpdated':
      case 'replayComplete':
        if (body.case === 'replayComplete') this.replayCompleteSeen = true;
        this.tasks.push({
          kind: 'frame',
          frame,
          at: this.timers.now(),
          resume: this.connectionResume,
        });
        this.kick();
        return;
      case 'resyncRequired': {
        const ids = body.value.conversationIds.map((id) => id.toLowerCase());
        const full = body.value.full || ids.length === 0;
        // docs/protocol.md "İstemcinin imleçleri": the server dropped frames of these
        // conversations from this connection's queue, so the coming `ReplayComplete` does not
        // cover what reached the client. Its cursors for them must not raise the watermarks; the
        // client fills from its own watermarks. Frames arrive in order, so the `ReplayComplete`
        // is still ahead in the task queue whenever this one precedes it on the wire.
        if (!this.replayCompleteSeen) {
          if (full) {
            this.connectionResume.since.clear();
            this.connectionResume.sinceRev.clear();
          } else {
            for (const id of ids) {
              this.connectionResume.since.delete(id);
              this.connectionResume.sinceRev.delete(id);
            }
          }
        }
        if (full) this.endReplay();
        else for (const id of ids) this.replaying.delete(id);
        this.requestSync(this.random() * this.tuning.resyncJitterMs, full ? 'full' : ids);
        return;
      }
      case 'conversationUpdated':
        // A hint: the truth is the next `/sync` ("İpuçları (M3)", [0, 2 s], coalesced).
        this.requestSync(this.random() * this.tuning.membershipSyncJitterMs, [
          body.value.conversationId.toLowerCase(),
        ]);
        return;
      case 'teamUpdated':
        // P5: re-read the teams after a uniform delay in [0, 10 s], coalesced.
        this.requestTeams(this.random() * this.tuning.teamsJitterMs);
        return;
      case 'typingIndicator':
        this.emitSafe(
          'typing',
          body.value.conversationId.toLowerCase(),
          body.value.userId.toLowerCase(),
        );
        return;
      case 'presenceUpdate':
        this.emitSafe(
          'presence',
          body.value.entries.map((entry) => ({
            userId: entry.userId.toLowerCase(),
            online: entry.status === PresenceStatus.ONLINE,
          })),
        );
        return;
      // Handled by the WebSocket client or the outbox; an unknown body is ignored (T8).
      case 'welcome':
      case 'pong':
      case 'ack':
      case 'error':
      case 'reconnect':
      case undefined:
        return;
      // M5 (m5-contracts): the call hint and the reserved call list belong to the call entry
      // (m5-client-core-calls); the chat engine ignores them as before the level knew them.
      case 'callHint':
      case 'callList':
        return;
    }
  }

  // ---------------------------------------------------------------------------------------
  // Operations of the outbox and the app (all through the queue)
  // ---------------------------------------------------------------------------------------

  /** Persist outbox changes. */
  writeOutbox(changes: {
    put?: readonly OutboxEntry[];
    delete?: readonly string[];
  }): Promise<void> {
    return this.writeQueue({
      ...(changes.put === undefined ? {} : { putOutbox: changes.put }),
      ...(changes.delete === undefined ? {} : { deleteOutbox: changes.delete }),
    });
  }

  /**
   * Mark an outbox entry transmitted ("İşlem kuyruğu (T14)" rule 3), only while it is still in
   * the committed outbox: a delete or a resolution committed before this task is not undone.
   * Resolves `false` when the entry is gone and nothing was written.
   */
  async markTransmitted(entry: OutboxEntry): Promise<boolean> {
    let written = false;
    await this.enqueueOp((tx) => {
      if (this.outboxIndex.get(entry.clientMsgId) !== entry.conversationId) return;
      tx.putOutbox(entry);
      written = true;
    });
    return written;
  }

  /** Persist operation-queue changes (sends and operations) in one write. */
  writeQueue(changes: {
    putOutbox?: readonly OutboxEntry[];
    deleteOutbox?: readonly string[];
    putOperations?: readonly StoredOperation[];
    deleteOperations?: readonly StoredOperation[];
  }): Promise<void> {
    return this.enqueueOp((tx) => {
      for (const id of changes.deleteOutbox ?? []) tx.deleteOutbox(id);
      for (const entry of changes.putOutbox ?? []) tx.putOutbox(entry);
      for (const op of changes.deleteOperations ?? []) tx.deleteOperation(op);
      for (const op of changes.putOperations ?? []) {
        // Rule 3: the message of this send is already stored, so its id is known.
        const id = op.clientMsgId === undefined ? undefined : this.storedSends.get(op.clientMsgId);
        if (id === undefined) {
          tx.putOperation(op);
        } else {
          const named: StoredOperation = { ...op, messageId: id };
          delete named.clientMsgId;
          tx.putOperation(named);
        }
      }
    });
  }

  /**
   * Apply a `SendMessage` `Ack`: the message (body, reply root and mentions from the entry; id,
   * seq and createdAt from the Ack), the operations that waited for its id, and the removal of the
   * outbox entry, in one write.
   */
  async applySendAck(entry: OutboxEntry, ack: Ack): Promise<void> {
    const query: HistoryQuery = { beforeSeq: ack.seq + 1n, limit: 1 };
    for (let attempt = 1; !(await this.applyAck(entry, ack)); attempt += 1) {
      let page: MessagePage | undefined;
      try {
        await this.waitUntil(this.catchUpNotBefore);
        page = await this.api.history(entry.conversationId, query);
      } catch (error) {
        // Not a member any more (404): nothing to read, the conversation goes with the next
        // `/sync`. Any other failure is tried again with the Ack in hand: giving the entry back
        // to the outbox sends the message again, to every member, so that comes last.
        if (!isYankiApiError(error) || error.status !== 404) {
          this.noteRetryAfter(error);
          if (attempt >= ACK_READ_ATTEMPTS || this.isDisposed()) throw error;
          await this.waitUntil(this.timers.now() + this.retryDelay(attempt));
          continue;
        }
      }
      await this.applyAck(entry, ack, { query, page });
      return;
    }
  }

  /** Resolves at `at` (now, when that has passed); rejects when the engine was disposed. */
  private async waitUntil(at: number): Promise<void> {
    const wait = at - this.timers.now();
    if (wait > 0) await new Promise<void>((resolve) => this.timers.setTimeout(resolve, wait));
    if (this.isDisposed()) throw new SyncEngineDisposedError();
  }

  /**
   * One attempt at a send's Ack. `false`, with nothing written: the message must be read first
   * (`read`). It lies at or below the history frontier and is not held, so `Wr` may already cover a
   * change of it (an edit, a reaction, a deletion made after a send whose first Ack was lost), and
   * the Ack, which carries no `rev`, would store the original state for good.
   */
  private async applyAck(
    entry: OutboxEntry,
    ack: Ack,
    read?: { query: HistoryQuery; page: MessagePage | undefined },
  ): Promise<boolean> {
    let applied = true;
    await this.enqueueOp(async (tx) => {
      const id = ack.id.toLowerCase();
      await tx.load([id, ...(read?.page?.messages.map((m) => m.id) ?? [])]);
      const current = tx.peek(entry.conversationId);
      if (
        read === undefined &&
        current?.synced === true &&
        ack.seq <= current.historyFrontier &&
        ack.seq >= current.visibleFromSeq &&
        tx.message(id) === undefined
      ) {
        applied = false;
        return;
      }
      if (read?.page !== undefined) {
        const c = tx.edit(entry.conversationId);
        if (c !== undefined) this.applyHistoryInto(tx, c, read.query, read.page);
      }
      const message: StoredMessage = {
        id,
        conversationId: entry.conversationId,
        seq: ack.seq,
        rev: 0n,
        senderId: this.userId ?? '',
        clientMsgId: entry.clientMsgId,
        body: entry.body,
        metadata: entry.metadata,
        createdAt:
          ack.createdAt === undefined
            ? this.timers.now()
            : Number(ack.createdAt.seconds) * 1000 + Math.floor(ack.createdAt.nanos / 1e6),
      };
      if (entry.parentId !== undefined) message.parentId = entry.parentId;
      const mentions = entry.mentions;
      if (mentions !== undefined && (mentions.userIds.length > 0 || mentions.everyone)) {
        message.mentions = { userIds: [...mentions.userIds], everyone: mentions.everyone };
      }
      // M4: the file message keeps the shape its pending row had (T12). The states the entry
      // carries are the upload's; the message's own event (read under the send's lock) is exact,
      // so a state already held wins over this estimate at the same rev, and an estimate does not
      // advance the seq cursor (applyMessage): the exact state replaces it at rev 0.
      if (entry.attachments !== undefined) {
        message.kind = 2;
        message.attachments =
          tx.message(id)?.attachments ?? entry.attachments.map((a) => ({ ...a }));
      }
      this.applyMessage(tx, message, 'appended', this.timers.now(), 'ack');
      tx.deleteOutbox(entry.clientMsgId);
    });
    return applied;
  }

  /**
   * Apply a `DeleteMessage` `Ack{id, rev}` (a source of the rev rule): the deleted state applies
   * only while the stored `rev` is strictly below the Ack's (M3 change); `deletedByModerator`
   * and `deletedAt` are estimates that a real state of the same `rev` replaces ("Silme (M3)").
   * `operation`, when given, leaves the queue in the same write.
   */
  applyDeleteAck(
    conversationId: string,
    messageId: string,
    rev: bigint,
    operation?: StoredOperation,
  ): Promise<void> {
    return this.enqueueOp(async (tx) => {
      const id = messageId.toLowerCase();
      await tx.load([id]);
      if (operation !== undefined) tx.deleteOperation(operation);
      const c = tx.edit(conversationId);
      if (c === undefined || rev <= 0n) return;
      const existing = tx.message(id);
      if (existing !== undefined && rev > existing.rev) {
        const deleted: StoredMessage = {
          id: existing.id,
          conversationId: existing.conversationId,
          seq: existing.seq,
          rev,
          senderId: existing.senderId,
          clientMsgId: existing.clientMsgId,
          body: '',
          metadata: '',
          createdAt: existing.createdAt,
          deletedAt: existing.deletedAt ?? this.timers.now(),
        };
        if (existing.parentId !== undefined) deleted.parentId = existing.parentId;
        if (existing.kind !== undefined) deleted.kind = existing.kind;
        if (existing.senderId !== this.userId) deleted.deletedByModerator = true;
        tx.putMessage(deleted);
        this.clearLayers(tx, deleted);
      }
      c.lastRev = maxBig(c.lastRev, rev);
      // Applied only to a held message; otherwise the change event or a fill brings it.
      if (existing !== undefined) setRevCursor(c, applyValue(revCursor(c), rev));
    });
  }

  /**
   * An edit or a reaction was answered with `Ack{rev}` (T2): not a source of state. The operation
   * becomes the pending layer until the stored `rev` reaches the Ack's (or leaves at once when it
   * already has, or when the message is not held); a reaction's Ack is a "my reaction" fact at
   * that `rev` (source 4).
   */
  applyOperationAck(operation: StoredOperation, rev: bigint): Promise<void> {
    return this.enqueueOp(async (tx) => {
      const id = operation.messageId ?? '';
      await tx.load([id]);
      const stored = tx.message(id);
      // Not held (evicted, or below a raised visibility frontier): there is nothing to lay the
      // change over, and any state read later is at least as new as this Ack. Kept, it would
      // wait for a state that may never come.
      if (stored === undefined || stored.rev >= rev) tx.deleteOperation(operation);
      else tx.putOperation({ ...operation, state: 'acked', ackRev: rev });
      if (
        (operation.kind === 'addReaction' || operation.kind === 'removeReaction') &&
        operation.emoji !== undefined
      ) {
        const next = mergeFacts(tx.local(id), id, operation.conversationId, [
          { emoji: operation.emoji, reacted: operation.kind === 'addReaction', rev },
        ]);
        if (next !== undefined) tx.putLocal(next);
      }
    });
  }

  /**
   * An edit, delete or reaction failed permanently (rule 5; docs/m3-plan.md P20 be): it leaves the
   * queue in this write, so its layer is gone and the message shows its stored state again. The
   * outbox tells the app through `operationFailed` once this write is committed; the code goes
   * there, not into the store (the stored `failed` state is no longer written).
   */
  failOperation(operation: StoredOperation, _code: string): Promise<void> {
    return this.writeQueue({ deleteOperations: [operation] });
  }

  /**
   * A send failed permanently: the entry stays as `failed` (M2) and every operation that waited
   * for its id falls with it (rule 4), in one write. Returns nothing; the outbox reports it.
   */
  failSend(entry: OutboxEntry, code: string): Promise<void> {
    return this.enqueueOp((tx) => {
      // Dropped meanwhile (discarded, or gone with its conversation): it does not come back.
      if (!this.outboxIndex.has(entry.clientMsgId)) return;
      this.dropSend(tx, entry.clientMsgId);
      tx.putOutbox({ ...entry, state: 'failed', error: code });
    });
  }

  /** Remove an outbox entry and the operations that wait for its id (rule 4). */
  private dropSend(tx: Transaction, clientMsgId: string): void {
    tx.deleteOutbox(clientMsgId);
    for (const op of this.operationMirror.values()) {
      if (op.clientMsgId === clientMsgId) tx.deleteOperation(op);
    }
  }

  /** Move the local read cursor forward (never back, never past `lastSeq`). */
  markReadLocal(conversationId: string, seq: bigint): Promise<void> {
    return this.enqueueOp(async (tx) => {
      const current = tx.peek(conversationId);
      if (current === undefined) return;
      const target = seq < current.lastSeq ? seq : current.lastSeq;
      const from = current.lastReadSeq;
      if (target <= from) return;
      const c = tx.edit(conversationId);
      if (c !== undefined) c.lastReadSeq = target;
      // P20 (hc): this device's report passes these replies. A cursor learned from elsewhere is
      // not moved here, so it marks nothing.
      await this.passUnseen(tx, conversationId, from, target);
    });
  }

  /**
   * This device's read report moved the read cursor of a conversation over `(from, to]`: the
   * Activity item of a reply there that the thread panel never drew here is marked "passed
   * unseen" (P20 (hc)). The log's replies are read at open, long before a report in practice; a
   * failed read is made again here.
   */
  private passUnseen(
    tx: Transaction,
    conversationId: string,
    from: bigint,
    to: bigint,
  ): Promise<void> | undefined {
    if (!this.replyItemsRead)
      return (this.replyLoad ?? this.loadReplyItems()).then(() =>
        this.markUnseen(tx, conversationId, from, to),
      );
    return this.markUnseen(tx, conversationId, from, to);
  }

  /**
   * The same pass for this device's own send (P20 (hd) (a)), in its write: the send waits for no
   * storage read. Before the log is read, its items in the range are marked when the read answers
   * ({@link passesBeforeRead}); the read is started again if it failed. Returns `undefined`
   * when no item lies in the range.
   */
  private passOwnSend(
    tx: Transaction,
    conversationId: string,
    from: bigint,
    to: bigint,
  ): Promise<void> | undefined {
    if (!this.replyItemsRead) {
      this.passesBeforeRead.push({ conversationId, from, to });
      if (this.replyLoad === undefined) void this.loadReplyItems();
    }
    return this.markUnseen(tx, conversationId, from, to);
  }

  /**
   * Marks the reply items in `(from, to]` of a conversation: the committed ones and those this
   * write stores (a reply first stored in the same write as the own root that passes it).
   */
  private markUnseen(
    tx: Transaction,
    conversationId: string,
    from: bigint,
    to: bigint,
  ): Promise<void> | undefined {
    const passed = (item: StoredActivity): boolean =>
      item.conversationId === conversationId &&
      item.seq > from &&
      item.seq <= to &&
      item.parentId !== undefined &&
      item.unseen !== true &&
      !this.seenReplies.has(item.messageId);
    // This write's items: marked in place (one record per item in the write).
    const put = tx.activityPut;
    const inWrite = new Set<string>();
    const fresh: number[] = [];
    for (let i = 0; i < put.length; i += 1) {
      const item = put[i];
      if (item === undefined) continue;
      inWrite.add(item.messageId);
      if (passed(item)) fresh.push(i);
    }
    const candidates: StoredActivity[] = [];
    for (const item of this.replyItems.values())
      if (passed(item) && !inWrite.has(item.messageId)) candidates.push(item);
    if (candidates.length === 0 && fresh.length === 0) return undefined;
    // The candidates' messages: one load (a message this write stores is held already).
    return tx.load(candidates.map((item) => item.messageId)).then(() => {
      for (const item of candidates)
        if (this.stillShown(item, tx.message(item.messageId)))
          tx.putActivity({ ...item, unseen: true });
      for (const i of fresh) {
        const item = put[i];
        if (item !== undefined && this.stillShown(item, tx.message(item.messageId)))
          put[i] = { ...item, unseen: true };
      }
    });
  }

  /**
   * Whether a reply's Activity item still says something true (P20 (gm), (hc)): its message is not
   * deleted and, for a mention, still mentions the user or everyone. A message not held counts.
   */
  private stillShown(item: StoredActivity, message: StoredMessage | undefined): boolean {
    const mentions = message?.mentions;
    return (
      message === undefined ||
      (message.deletedAt === undefined &&
        (item.kind === 'threadReply' ||
          mentions?.everyone === true ||
          mentions?.userIds.includes(this.userId ?? '') === true))
    );
  }

  /**
   * The server acknowledged `MarkRead{seq}`: the cursor is at least `seq`, and reaching the end
   * is a reset point of the mention counter (T4 base source 2 a).
   */
  markReadAcked(conversationId: string, seq: bigint): Promise<void> {
    return this.enqueueOp((tx) => {
      this.readCursorReached(tx, conversationId, seq);
    });
  }

  /** The app read the member list: it is no longer stale. */
  noteMembersRead(conversationId: string, membersRev: bigint): Promise<void> {
    return this.enqueueOp((tx) => {
      const current = tx.peek(conversationId);
      if (current === undefined || membersRev < current.membersRev) return;
      const c = tx.edit(conversationId);
      if (c === undefined) return;
      c.membersRev = membersRev;
      c.membersStale = false;
    });
  }

  /**
   * Reconcile now: `/sync`, then fill every hole. Resolves after the next `/sync` completed
   * (`true`: applied; `false`: it failed), one whose request left after this call; the fills it
   * triggers may still be running. A disposed engine resolves at once, with `false`.
   */
  reconcile(): Promise<boolean> {
    if (this.isDisposed()) return Promise.resolve(false);
    return new Promise<boolean>((resolve) => {
      this.syncWaiters.push(resolve);
      this.requestSync(0, 'full');
    });
  }

  /**
   * Load the page below the history frontier (what the UI scrolls into). The frontier moves
   * down when the page is contiguous with it. Resolves with `hasMore`.
   */
  async loadOlder(conversationId: string, limit = 50): Promise<boolean> {
    const c = this.mirror.get(conversationId);
    if (c?.synced !== true) return false;
    // Nothing visible below the frontier (rule 3 keeps it at or above visibleFromSeq − 1).
    if (c.historyFrontier <= c.visibleFromSeq - 1n) return false;
    const query: HistoryQuery = { beforeSeq: c.historyFrontier + 1n, limit };
    const page = await this.api.history(conversationId, query);
    await this.applyHistoryPage(conversationId, query, page);
    return page.hasMore;
  }

  /**
   * Read the history around `seq` and store it (docs/m3-plan.md P19 f): at or below the history
   * frontier as a detached range, above it into the live window. See `ChatClient.loadAround`.
   */
  async loadAround(
    conversationId: string,
    seq: bigint,
    direction: AroundDirection = 'around',
    limit = 50,
  ): Promise<AroundResult> {
    const c = this.mirror.get(conversationId);
    if (c?.synced !== true) return { hasOlder: false, hasNewer: false };
    const size = Math.max(1, Math.min(100, Math.floor(limit)));
    const queries: HistoryQuery[] =
      direction === 'older'
        ? [{ beforeSeq: seq, limit: size }]
        : direction === 'newer'
          ? [{ afterSeq: seq, limit: size }]
          : [
              { beforeSeq: seq + 1n, limit: Math.max(1, Math.ceil(size / 2)) },
              { afterSeq: seq, limit: Math.max(1, Math.floor(size / 2)) },
            ];
    const pages = await Promise.all(queries.map((q) => this.api.history(conversationId, q)));
    let result: AroundResult = { hasOlder: false, hasNewer: false };
    await this.enqueueOp(async (tx) => {
      tx.page = true;
      result = await this.applyAround(tx, conversationId, seq, queries, pages);
    });
    return result;
  }

  /** Read a thread page and store what it carries; no watermark moves ("Thread (T1)"). */
  applyThreadPage(conversationId: string, page: ThreadPage): Promise<void> {
    return this.enqueueOp(async (tx) => {
      tx.page = true;
      const messages = page.root === undefined ? page.replies : [page.root, ...page.replies];
      await tx.load(messages.map((m) => m.id));
      const c = tx.edit(conversationId) ?? tx.createStub(conversationId);
      for (const message of messages) {
        if (message.conversationId !== conversationId) continue;
        this.applyMessageState(tx, c, message);
      }
      this.applyEnvelope(tx, conversationId, messages, page.myReactions);
    });
  }

  /** `GET /api/v1/teams` now (coalesced with a read already running). */
  refreshTeams(): Promise<void> {
    this.teamsTimer.clear();
    this.teamsDeadline = Number.POSITIVE_INFINITY;
    return this.runTeams();
  }

  // ---------------------------------------------------------------------------------------
  // Applying HTTP results (public so a fixture runner can feed scripted responses)
  // ---------------------------------------------------------------------------------------

  /**
   * Apply a `/sync` response. `snapshot` is the watermark state when the request left. `judge`: the
   * rows are the whole answer of the engine's own `/sync`, so it also judges the outbox: the entries
   * of a conversation that two such answers in a row do not list leave with it (docs/protocol.md
   * "Outbox kuralları (T11)").
   */
  applySync(
    result: SyncResult,
    snapshot: SyncSnapshot = this.snapshot(),
    judge = false,
  ): Promise<void> {
    let unlisted: Set<string> | undefined;
    const behind = new Map<string, bigint>();
    const { lineage } = result;
    let known: string | undefined;
    return this.enqueueOp(async (tx) => {
      // Rule 6: no value held (the first run that knows it) or none sent (an older server) is no reset.
      if (lineage !== undefined) known = await this.storage.kv.get(LINEAGE_KEY);
      const restored = known !== undefined && known !== lineage;
      if (restored) {
        tx.restored = true;
        // An event that arrived while the request was out went with the held state: read once more.
        tx.needSync = true;
      }
      const listed = new Set<string>();
      const teams = new Set(this.teamList.map((t) => t.id));
      for (const row of result.conversations) {
        listed.add(row.id);
        await this.pruneStub(tx, row);
        this.applySyncRow(tx, row, snapshot.get(row.id), behind, restored);
        // P5: a team this client does not know → read the teams.
        if (row.teamId !== undefined && !teams.has(row.teamId)) tx.needTeams = true;
      }
      // Removal only for conversations the request already knew: a stub created by an event
      // after the request left is newer than the response.
      for (const id of snapshot.keys()) {
        if (!listed.has(id) && tx.peek(id) !== undefined) tx.deleteConversation(id);
      }
      if (!judge) return;
      // The server refuses these for good, and no view shows them any more. One answer never
      // decides: the user may have been added back since it was read. The first one asks for one
      // more `/sync` (once per entry), and the drop is that one's; when a newer `/sync` is asked for
      // already, by a hint that came meanwhile, it waits for that one.
      unlisted = new Set();
      let dropped = 0;
      for (const [id, conversationId] of this.outboxIndex) {
        if (listed.has(conversationId) || tx.peek(conversationId) !== undefined) continue;
        if (!this.unlistedSends.has(id)) tx.needSync = true;
        else if (this.syncPendingDeadline === null) {
          this.dropSend(tx, id);
          dropped += 1;
          continue;
        }
        unlisted.add(id);
      }
      if (dropped > 0)
        this.logger.info('sends to conversations the user is no longer in dropped', {
          count: dropped,
        });
    }).then(async () => {
      if (unlisted !== undefined) this.unlistedSends = unlisted;
      // After the rows: a crash in between only starts over once more.
      if (lineage !== undefined && known !== lineage)
        await this.storage.kv.set(LINEAGE_KEY, lineage);
      // Committed: the reads the server never got go again (one request per finding).
      for (const [id, seq] of behind) this.emitSafe('readBehind', id, seq);
    });
  }

  /** Apply one conversation row (a create or join response); removes nothing. */
  applyConversationRow(row: SyncConversation): Promise<void> {
    return this.applySync({ conversations: [row], serverTime: 0 }, new Map());
  }

  /** Apply a history page read with `query`. */
  applyHistoryPage(conversationId: string, query: HistoryQuery, page: MessagePage): Promise<void> {
    return this.enqueueOp(async (tx) => {
      tx.page = true;
      await tx.load(page.messages.map((m) => m.id));
      const c = tx.edit(conversationId) ?? tx.createStub(conversationId);
      this.applyHistoryInto(tx, c, query, page);
    });
  }

  /** Apply a change page read with `sinceRev`. */
  applyChangesPage(conversationId: string, sinceRev: bigint, page: ChangesPage): Promise<void> {
    return this.enqueueOp(async (tx) => {
      tx.page = true;
      await tx.load(page.changes.map((m) => m.id));
      const c = tx.edit(conversationId) ?? tx.createStub(conversationId);
      for (const message of page.changes) {
        if (message.conversationId !== conversationId) continue;
        this.applyMessageState(tx, c, message);
      }
      this.applyEnvelope(tx, conversationId, page.changes, page.myReactions);
      const from = sinceRev + 1n;
      const to = page.rangeToRev;
      if (from > to) return;
      c.lastRev = maxBig(c.lastRev, to);
      setRevCursor(c, applyRange(revCursor(c), from, to));
    });
  }

  /** The states and range of a history page, into an edited conversation. */
  private applyHistoryInto(
    tx: Transaction,
    c: StoredConversation,
    query: HistoryQuery,
    page: MessagePage,
  ): void {
    for (const message of page.messages) {
      if (message.conversationId !== c.id) continue;
      this.applyMessageState(tx, c, message);
    }
    this.applyEnvelope(tx, c.id, page.messages, page.myReactions);
    const { rangeFrom: from, rangeTo: to } = page;
    // The range starts above `afterSeq + 1` only because of the visibility frontier (rule 2): what
    // lies below it is history, not a hole. An empty range says so too (added back without the
    // history, nothing written since); without it the hole would stay until the next `/sync`.
    if (
      query.afterSeq !== undefined &&
      from > query.afterSeq + 1n &&
      query.afterSeq <= c.seqWatermark
    )
      raiseFrontier(c, from - 1n);
    if (from > to) return;
    c.lastSeq = maxBig(c.lastSeq, to);
    if (query.afterSeq === undefined) {
      // `beforeSeq` or the latest page. Contiguous with the frontier: the frontier moves
      // down. The latest page above the watermark is the skip of a large gap (rule 4): its
      // lower end becomes the frontier and the gap becomes history.
      if (to >= c.historyFrontier && from - 1n < c.historyFrontier) {
        c.historyFrontier = from - 1n;
        this.absorbRanges(c);
      } else if (query.beforeSeq === undefined && from - 1n > c.seqWatermark) {
        raiseFrontier(c, from - 1n);
      }
    }
    setSeqCursor(c, applyRange(seqCursor(c), from, to));
  }

  /** Detached ranges the live window reached merge into it: `H` drops to their lower end. */
  private absorbRanges(c: StoredConversation): void {
    let ranges = c.detachedRanges;
    if (ranges === undefined) return;
    for (let reached = true; reached;) {
      reached = false;
      for (const r of ranges) {
        if (r.to >= c.historyFrontier) {
          if (r.from - 1n < c.historyFrontier) c.historyFrontier = r.from - 1n;
          ranges = ranges.filter((x) => x !== r);
          reached = true;
          break;
        }
      }
    }
    if (ranges.length === 0) delete c.detachedRanges;
    else c.detachedRanges = ranges;
  }

  private async applyAround(
    tx: Transaction,
    conversationId: string,
    seq: bigint,
    queries: readonly HistoryQuery[],
    pages: readonly MessagePage[],
  ): Promise<AroundResult> {
    await tx.load(pages.flatMap((p) => p.messages.map((m) => m.id)));
    const c = tx.edit(conversationId);
    if (c === undefined) return { hasOlder: false, hasNewer: false };
    const below = c.visibleFromSeq > 1n ? c.visibleFromSeq : 1n;
    if (seq > c.historyFrontier) {
      // The live window: the pages fill its holes like any history page; no range.
      pages.forEach((page, i) => {
        this.applyHistoryInto(tx, c, queries[i] ?? {}, page);
      });
      return {
        hasOlder: c.historyFrontier >= below,
        hasNewer: c.lastSeq > c.seqWatermark,
      };
    }
    const spans: ValueSpan[] = [];
    pages.forEach((page) => {
      for (const message of page.messages) {
        if (message.conversationId === conversationId) this.applyMessageState(tx, c, message);
      }
      this.applyEnvelope(tx, conversationId, page.messages, page.myReactions);
      if (page.rangeFrom <= page.rangeTo) {
        spans.push({ from: page.rangeFrom, to: page.rangeTo });
        c.lastSeq = maxBig(c.lastSeq, page.rangeTo);
      }
    });
    const now = this.timers.now();
    let ranges = [...(c.detachedRanges ?? [])];
    for (const span of spans) {
      if (span.to >= c.historyFrontier) {
        // Reaches the live window: merge into it (every visible seq between is held).
        if (span.from - 1n < c.historyFrontier) c.historyFrontier = span.from - 1n;
        setSeqCursor(c, applyRange(seqCursor(c), span.from, span.to));
      } else {
        ranges = addRange(ranges, { from: span.from, to: span.to, usedAt: now });
      }
    }
    c.detachedRanges = ranges;
    this.absorbRanges(c);
    ranges = c.detachedRanges ?? [];
    const target = ranges.find((r) => r.from <= seq && seq <= r.to);
    if (target !== undefined) target.usedAt = now;
    // At most MAX_DETACHED_RANGES: the least recently used goes, messages included.
    while (ranges.length > MAX_DETACHED_RANGES) {
      let victim: DetachedRange | undefined;
      for (const r of ranges) {
        if (r === target) continue;
        if (victim === undefined || r.usedAt < victim.usedAt) victim = r;
      }
      if (victim === undefined) break;
      tx.deleteSpan({ conversationId, from: victim.from, to: victim.to });
      const gone = victim;
      ranges = ranges.filter((r) => r !== gone);
    }
    if (ranges.length === 0) delete c.detachedRanges;
    else c.detachedRanges = ranges;
    if (target === undefined) {
      return { hasOlder: c.historyFrontier >= below, hasNewer: c.lastSeq > c.seqWatermark };
    }
    const next = ranges.find((r) => r.from > target.to)?.from ?? c.historyFrontier + 1n;
    return {
      range: { from: target.from, to: target.to },
      hasOlder: target.from > below,
      hasNewer: target.to + 1n < next,
    };
  }

  // ---------------------------------------------------------------------------------------
  // The queue
  // ---------------------------------------------------------------------------------------

  private enqueueOp(run: (tx: Transaction) => Promise<void> | void): Promise<void> {
    // After dispose nothing new is written: a late HTTP page or Ack must not write into a store
    // the app may be deleting (`ChatClient.shutdown`, T13). What was queued before still runs.
    if (this.disposed) return Promise.reject(new SyncEngineDisposedError());
    return new Promise<void>((resolve, reject) => {
      this.tasks.push({
        kind: 'op',
        run,
        settle: (error) => {
          if (error === undefined) resolve();
          else
            reject(
              error instanceof Error
                ? error
                : new Error('sync engine task failed', { cause: error }),
            );
        },
      });
      this.kick();
    });
  }

  private kick(): void {
    if (this.draining) return;
    this.draining = true;
    void this.drain();
  }

  private async drain(): Promise<void> {
    try {
      while (this.tasks.length > 0) {
        const first = this.tasks[0];
        if (first === undefined) break;
        if (first.kind === 'op') {
          this.tasks.shift();
          const tx = new Transaction(this.storage, this.mirror);
          try {
            await first.run(tx);
            await this.commit(tx);
            first.settle();
          } catch (error) {
            this.failed(error);
            first.settle(error);
          }
          continue;
        }
        const frames: FrameTask[] = [];
        while (frames.length < this.tuning.maxFramesPerWrite) {
          const next = this.tasks[0];
          if (next?.kind !== 'frame') break;
          this.tasks.shift();
          frames.push(next);
        }
        const tx = new Transaction(this.storage, this.mirror);
        try {
          await this.applyFrames(tx, frames);
          await this.commit(tx);
        } catch (error) {
          // Nothing of these frames is committed, so no watermark claims them: the next
          // reconciliation finds the holes and fills them. A later `ReplayComplete` must not
          // claim them either.
          for (const id of frameConversations(frames)) this.distrustReplay(id);
          this.failed(error);
          this.requestSync(this.random() * this.tuning.resyncJitterMs);
        }
      }
    } finally {
      this.draining = false;
      for (const resolve of this.drained.splice(0)) resolve();
    }
  }

  private failed(error: unknown): void {
    this.logger.warn('a sync engine write failed', { error });
    this.emitSafe('error', error);
  }

  private async commit(tx: Transaction): Promise<void> {
    await this.decideActivity(tx);
    // This device's own sends passed these ranges (P20 (hd) (a)), after the items this write
    // stores are decided (a reply stored with the own root that passes it); a pass with nothing
    // to mark waits for nothing.
    for (const { conversationId, from, to } of tx.passed) {
      if (tx.peek(conversationId) === undefined) continue;
      const pending = this.passOwnSend(tx, conversationId, from, to);
      if (pending !== undefined) await pending;
    }
    // A reply marked "passed unseen" that is deleted or no longer mentions the user loses the mark
    // (P20 (hc)): nothing is left to see.
    for (const message of tx.dirtyMessages.values()) {
      const item = this.replyItems.get(message.id);
      if (item?.unseen === true && !this.stillShown(item, message))
        tx.putActivity({ ...item, unseen: false });
    }
    // A conversation removed or reset drops the layers of its acknowledged operations: the server
    // holds their change, and the state that ends the layer may never be read again here.
    for (const id of tx.deleted) {
      for (const op of this.operationsOf(tx, id)) if (op.state === 'acked') tx.deleteOperation(op);
    }
    if (tx.empty) {
      if (tx.needSync) this.requestSync(this.random() * this.tuning.membershipSyncJitterMs);
      if (tx.needTeams) this.requestTeams(this.random() * this.tuning.teamsJitterMs);
      return;
    }
    await this.storage.write(tx.toBatch());
    // Committed: the mirrors follow.
    const removed: string[] = [];
    for (const id of tx.deleted) {
      // Replay frames applied before the reset or removal are gone with it.
      this.distrustReplay(id);
      if (!tx.drafts.has(id)) removed.push(id);
      this.mirror.delete(id);
      this.unreadIndex.delete(id);
      this.myThreads.delete(id);
      // Removed or reset with its messages: whatever it holds from now on passes commit.
      this.heldBefore.delete(id);
      this.clearFill(id);
    }
    for (const [id, draft] of tx.drafts) this.mirror.set(id, draft);
    if (tx.deleted.size > 0 || tx.activityPut.length > 0) {
      // A removed conversation took its items along; the log keeps the newest items only (orders
      // are dense), so the older ones are gone there.
      const floor = this.activityOrder - ACTIVITY_LOG_LIMIT;
      for (const [id, item] of this.replyItems)
        if (item.order < floor || tx.deleted.has(item.conversationId)) this.replyItems.delete(id);
      for (const item of tx.activityPut)
        if (item.parentId !== undefined) this.replyItems.set(item.messageId, item);
    }
    for (const span of tx.spanDelete) {
      // Evicted messages may include an own reply: what is "my thread" is scanned again.
      this.myThreads.delete(span.conversationId);
      const evicted = this.mirror.get(span.conversationId);
      if (evicted !== undefined) this.heldBefore.set(span.conversationId, evicted.lastSeq);
      const index = this.unreadIndex.get(span.conversationId);
      for (const set of index === undefined ? [] : [index.replies, index.own]) {
        for (const seq of [...set]) if (seq >= span.from && seq <= span.to) set.delete(seq);
      }
    }
    // Only entries this write removed: the own event and the Ack of one send both delete it,
    // and the second must not report it resolved again.
    const resolved = [...tx.outboxDelete].filter((id) => this.outboxIndex.has(id));
    for (const id of tx.outboxDelete) {
      this.outboxIndex.delete(id);
      this.storedSends.delete(id);
    }
    for (const [id, entry] of tx.outboxPut) this.outboxIndex.set(id, entry.conversationId);
    for (const message of tx.dirtyMessages.values()) {
      this.indexUnread(message);
      if (message.senderId === this.userId) {
        this.noteMyThread(message.conversationId, message.parentId ?? message.id, true);
        if (this.outboxIndex.get(message.clientMsgId) === message.conversationId)
          this.storedSends.set(message.clientMsgId, message.id);
      }
    }
    const operationsChanged = tx.operationPut.size > 0 || tx.operationDelete.size > 0;
    for (const id of tx.operationDelete) this.operationMirror.delete(id);
    for (const [id, op] of tx.operationPut) this.operationMirror.set(id, op);
    const conversations = [...new Set([...tx.drafts.keys(), ...tx.deleted])];
    if (tx.restored) {
      // Message ids of the old line: an operation queued from now on waits for its send's new id.
      this.storedSends.clear();
      this.emitSafe('restored');
    }
    if (resolved.length > 0) this.emitSafe('outboxResolved', resolved);
    if (operationsChanged) this.emitSafe('operations');
    if (conversations.length > 0 || tx.messagesChanged.size > 0) {
      this.emitSafe('changed', {
        conversations,
        messages: [...tx.messagesChanged],
        removed,
      });
    }
    if (tx.activityPut.length > 0) this.emitSafe('activity');
    if (tx.needSync) this.requestSync(this.random() * this.tuning.membershipSyncJitterMs);
    if (tx.needTeams) this.requestTeams(this.random() * this.tuning.teamsJitterMs);
    for (const id of tx.drafts.keys()) this.checkHoles(id, tx.fillNow.has(id), tx.page);
  }

  // ---------------------------------------------------------------------------------------
  // Frame application
  // ---------------------------------------------------------------------------------------

  private async applyFrames(tx: Transaction, frames: readonly FrameTask[]): Promise<void> {
    const ids: string[] = [];
    for (const { frame } of frames) {
      const body = frame.body;
      if (
        (body.case === 'messageAppended' || body.case === 'messageChanged') &&
        body.value.message !== undefined
      ) {
        ids.push(body.value.message.id.toLowerCase());
      } else if (body.case === 'ownReactionsUpdated') {
        ids.push(body.value.messageId.toLowerCase());
      }
    }
    await tx.load(ids);
    for (const { frame, at, resume } of frames) {
      const body = frame.body;
      switch (body.case) {
        case 'messageAppended':
          if (body.value.message !== undefined) {
            const live = body.value.path === DeliveryPath.UNSPECIFIED;
            this.applyMessage(
              tx,
              messageFromProto(body.value.message),
              'appended',
              at,
              live ? 'live' : 'stored',
            );
          }
          break;
        case 'messageChanged':
          if (body.value.message !== undefined) {
            this.applyMessage(tx, messageFromProto(body.value.message), 'changed', at, 'stored');
          }
          break;
        case 'ownReactionsUpdated': {
          // "Benim tepkim" source 2: the caller's complete set at the frame's rev.
          const id = body.value.messageId.toLowerCase();
          const conversationId = body.value.conversationId.toLowerCase();
          const next = mergeFacts(
            tx.local(id),
            id,
            conversationId,
            completeSetFacts(body.value.emojis, body.value.rev),
          );
          if (next !== undefined) tx.putLocal(next);
          break;
        }
        case 'readUpdated':
          this.readCursorReached(
            tx,
            body.value.conversationId.toLowerCase(),
            body.value.lastReadSeq,
          );
          break;
        case 'membershipChanged': {
          const id = body.value.conversationId.toLowerCase();
          const self = this.userId;
          const added = body.value.addedUserIds.map((u) => u.toLowerCase());
          const removed = body.value.removedUserIds.map((u) => u.toLowerCase());
          const current = tx.peek(id);
          const selfAdded = self !== null && added.includes(self);
          const selfRemoved = self !== null && removed.includes(self);
          // docs/protocol.md "Üyelik ipuçları": own change or an unknown conversation → /sync.
          if (selfAdded || selfRemoved || current === undefined) tx.needSync = true;
          if (current === undefined || body.value.membersRev <= current.membersRev) break;
          if (selfRemoved) {
            tx.deleteConversation(id);
          } else if (!current.membersStale) {
            const c = tx.edit(id);
            if (c !== undefined) c.membersStale = true;
          }
          break;
        }
        case 'replayComplete': {
          // A `ReplayComplete` of a connection that has since closed covers a replay that was
          // voided with it (a ResyncRequired or a failed write may have trimmed that connection's
          // cursors, not this one's): it tells what exists, but raises no watermark and does not
          // end the current connection's replay.
          const live = resume === this.connectionResume;
          for (const cursor of body.value.cursors) {
            const id = cursor.conversationId.toLowerCase();
            const c = tx.edit(id);
            if (c === undefined) continue;
            // An authoritative read of (since, throughSeq]: valid while the watermark is still
            // at or above the Hello's value (a reset in between lowered it).
            // A distrusted replay (see distrustReplay) still tells what exists: the values
            // become known, so the normal hole fill reads what the client does not hold.
            const since = live ? resume.since.get(id) : undefined;
            if (cursor.throughSeq !== undefined) {
              c.lastSeq = maxBig(c.lastSeq, cursor.throughSeq);
              if (since !== undefined && since <= c.seqWatermark) {
                setSeqCursor(c, raiseTo(seqCursor(c), cursor.throughSeq));
              }
            }
            const sinceRev = live ? resume.sinceRev.get(id) : undefined;
            if (cursor.throughRev !== undefined) {
              c.lastRev = maxBig(c.lastRev, cursor.throughRev);
              if (sinceRev !== undefined && sinceRev <= c.revWatermark) {
                setRevCursor(c, raiseTo(revCursor(c), cursor.throughRev));
              }
            }
          }
          if (live) this.endReplay();
          break;
        }
        // Not queued as frames (see handleFrame).
        case 'conversationUpdated':
        case 'teamUpdated':
        case 'callHint':
        case 'callList':
        case 'welcome':
        case 'pong':
        case 'ack':
        case 'error':
        case 'resyncRequired':
        case 'reconnect':
        case 'typingIndicator':
        case 'presenceUpdate':
        case undefined:
          break;
      }
    }
  }

  /**
   * The read cursor is at least `seq` (`ReadUpdated`, the `MarkRead` Ack). Reaching
   * `max(lastSeq of the base, W)` is a reset point `(0, r)` of the mention counter (T4).
   */
  private readCursorReached(tx: Transaction, conversationId: string, seq: bigint): void {
    const current = tx.peek(conversationId);
    if (current === undefined) return;
    // Reading to the base's own lastSeq with nothing newer held is a reset point too: on an equal
    // seq the reset point wins (P20 bd), so the badge goes out at once, not at the next /sync.
    const end = maxBig(baseSeq(current), current.seqWatermark);
    const base = current.mentionBase;
    const reset = seq >= end && (base === undefined ? end > 0n : base.seq < end || base.count > 0);
    if (seq <= current.lastReadSeq && !reset) return;
    const c = tx.edit(conversationId);
    if (c === undefined) return;
    if (seq > c.lastReadSeq) c.lastReadSeq = seq;
    if (reset) setMentionBase(c, 0, end, 'reset');
  }

  /**
   * Apply one message event (or an Ack's message) to its conversation. `source`: `live` for a
   * `MessageAppended` without `path`, `ack` for the own send's Ack, `stored` for the rest.
   */
  private applyMessage(
    tx: Transaction,
    message: ChatMessageRecord,
    kind: 'appended' | 'changed',
    at: number,
    source: 'live' | 'ack' | 'stored',
  ): void {
    const current = tx.peek(message.conversationId);
    // Below the visibility frontier (K7): a late frame from before a removal and re-add. The
    // member may not hold it; its seq and rev are history, never a hole.
    if (current?.synced === true && message.seq < current.visibleFromSeq) return;
    const held = tx.message(message.id);
    const known = held !== undefined;
    // A late MessageAppended for a history message (seq ≤ H) that is not held may carry a state
    // older than a change the rev watermark already covers (Wr starts at /sync's lastRev, rule
    // 2): it is not stored; the history page brings the current state. For an Ack `applySendAck`
    // has read that page.
    if (
      kind === 'appended' &&
      source !== 'ack' &&
      !known &&
      current?.synced === true &&
      message.seq <= current.historyFrontier
    ) {
      return;
    }
    const c = tx.edit(message.conversationId) ?? tx.createStub(message.conversationId);
    this.applyMessageState(tx, c, message);
    if (kind === 'appended') {
      // M4: the Ack of a file message knows the upload's states, not the ones its rev 0 carries
      // (read under the send's lock, "Gönderim (M4)" step 10). Its seq stays a hole until the own
      // `MessageAppended` (or, when that is lost, the fill or the reconnect) brings the exact state.
      const estimated = source === 'ack' && !known && message.attachments !== undefined;
      if (!estimated) setSeqCursor(c, applyValue(seqCursor(c), message.seq));
      if (!known) c.lastReceivedAt = at;
      // "Thread (T1)" rule 2: a new root seen live (or from its own Ack) has no reply yet.
      if (
        !known &&
        source !== 'stored' &&
        message.parentId === undefined &&
        message.rev === 0n &&
        message.thread === undefined
      ) {
        const next = mergeThreadBase(tx.local(message.id), message.id, message.conversationId, {
          replyCount: 0,
          lastReplySeq: 0n,
        });
        if (next !== undefined) tx.putLocal(next);
      }
      if (this.userId !== null && message.senderId === this.userId) {
        // docs/protocol.md "Gönderim", "Thread (T1)": the sender's other devices advance the
        // read cursor on an own root (not on an own reply), and the root is a reset point of
        // the mention counter at its seq (T4 base source 2 b). `parentId` never changes, so a
        // message held as a reply stays one when a node below level 3 sends it without the field.
        // M5 (P12, "Arama kartı"): from level 5 the server's call card is not that: it moves no
        // cursor and resets no counter (it still counts as one's own, never unread).
        if (
          message.parentId === undefined &&
          held?.parentId === undefined &&
          !(message.kind === MessageKind.CALL && this.level() >= FEATURE_LEVEL_M5)
        ) {
          if (message.seq > c.lastReadSeq) {
            // This device's own send (its Ack, or its own event while the entry is still in the
            // outbox) passes the range as its read report would (P20 (hd) (a)); another
            // device's send is a cursor learned from elsewhere.
            if (
              source === 'ack' ||
              this.outboxIndex.get(message.clientMsgId) === message.conversationId
            )
              tx.passed.push({
                conversationId: message.conversationId,
                from: c.lastReadSeq,
                to: message.seq,
              });
            c.lastReadSeq = message.seq;
          }
          setMentionBase(c, 0, message.seq, 'reset');
        }
        if (this.outboxIndex.get(message.clientMsgId) === message.conversationId) {
          tx.deleteOutbox(message.clientMsgId);
        }
      }
    } else {
      setRevCursor(c, applyValue(revCursor(c), message.rev));
    }
  }

  /** The operations of a conversation as this transaction sees them. */
  private operationsOf(tx: Transaction, conversationId: string): StoredOperation[] {
    const out: StoredOperation[] = [];
    for (const [id, op] of this.operationMirror) {
      if (op.conversationId !== conversationId || tx.operationDelete.has(id)) continue;
      out.push(tx.operationPut.get(id) ?? op);
    }
    for (const [id, op] of tx.operationPut) {
      if (op.conversationId === conversationId && !this.operationMirror.has(id)) out.push(op);
    }
    return out;
  }

  /** Acknowledged operations whose state has arrived leave the queue (rule 7). */
  private clearLayers(tx: Transaction, stored: StoredMessage): void {
    for (const op of this.operationsOf(tx, stored.conversationId)) {
      if (
        op.messageId === stored.id &&
        op.state === 'acked' &&
        op.ackRev !== undefined &&
        stored.rev >= op.ackRev
      ) {
        tx.deleteOperation(op);
      }
    }
  }

  /**
   * The rev rule: a state applies only when its rev is not below the stored one. The thread
   * summary merges by its own rule, whatever the rev rule decided ("Thread (T1)" rule 1), and a
   * state's "my reaction" knowledge is kept where the stored summary stops saying it.
   */
  private applyMessageState(
    tx: Transaction,
    c: StoredConversation,
    message: ChatMessageRecord,
  ): void {
    const existing = tx.message(message.id);
    const state = storedForm(message);
    let current = existing;
    if (existing === undefined || state.rev >= existing.rev) {
      if (existing === undefined || !sameMessage(existing, state)) tx.putMessage(state);
      current = state;
      this.clearLayers(tx, state);
      if (existing === undefined) this.firstApplied(tx, c, state);
    }
    // Rule 3: operations that waited for this send's id name the message now, whatever brought
    // it (the Ack, the own event, or a page or fill when those were lost).
    if (this.userId !== null && message.senderId === this.userId) {
      for (const op of this.operationsOf(tx, message.conversationId)) {
        if (op.clientMsgId === undefined || op.clientMsgId !== message.clientMsgId) continue;
        const named: StoredOperation = { ...op, messageId: message.id };
        delete named.clientMsgId;
        tx.putOperation(named);
      }
    }
    let local = tx.local(message.id);
    if (message.thread !== undefined) {
      const next = mergeThreadBase(local, message.id, message.conversationId, message.thread);
      if (next !== undefined) {
        tx.putLocal(next);
        local = next;
      }
    }
    if (this.userId !== null && current?.reactions !== undefined) {
      const sources = existing === undefined ? [state] : [state, existing];
      const facts = silentFacts(current, sources, this.userId);
      if (facts.length > 0) {
        const next = mergeFacts(local, message.id, message.conversationId, facts);
        if (next !== undefined) tx.putLocal(next);
      }
    }
    c.lastSeq = maxBig(c.lastSeq, message.seq);
    c.lastRev = maxBig(c.lastRev, message.rev);
    if (message.createdAt > (c.lastMessageAt ?? 0)) c.lastMessageAt = message.createdAt;
  }

  /**
   * A message stored here for the first time: the mention marks (first applied at `rev` 0,
   * T4) and the Activity candidate (P19 h).
   */
  private firstApplied(tx: Transaction, c: StoredConversation, state: StoredMessage): void {
    const self = this.userId;
    if (self === null || state.senderId === self) return;
    if (state.rev === 0n && state.mentions !== undefined) {
      if (state.mentions.userIds.includes(self) && state.seq > baseSeq(c)) {
        c.mentionSeqs = insertSeq(c.mentionSeqs, state.seq);
      }
      if (state.mentions.everyone && state.seq > (c.everyoneSeq ?? 0n)) c.everyoneSeq = state.seq;
    }
    if (state.seq > c.lastReadSeq)
      tx.firstStored.push({ message: state, lastReadSeq: c.lastReadSeq });
  }

  /** The Activity items of the messages this write stores for the first time (P19 h). */
  private async decideActivity(tx: Transaction): Promise<void> {
    const self = this.userId;
    if (self === null || tx.firstStored.length === 0) return;
    for (const { message } of tx.firstStored) {
      const c = tx.peek(message.conversationId);
      if (c === undefined || tx.message(message.id) === undefined) continue;
      const level = c.notifyLevel ?? 'all';
      const muted = c.muted === true;
      let kind: StoredActivity['kind'] | undefined;
      if (message.mentions?.userIds.includes(self) === true) kind = 'mention';
      else if (message.mentions?.everyone === true && level !== 'none' && !muted) kind = 'everyone';
      else if (message.parentId !== undefined && level !== 'none' && !muted) {
        if (await this.inMyThread(tx, message.conversationId, message.parentId, self))
          kind = 'threadReply';
      }
      if (kind === undefined) continue;
      const item: StoredActivity = {
        messageId: message.id,
        conversationId: message.conversationId,
        seq: message.seq,
        kind,
        senderId: message.senderId,
        createdAt: message.createdAt,
        order: this.activityOrder,
      };
      if (message.parentId !== undefined) item.parentId = message.parentId;
      this.activityOrder += 1;
      tx.putActivity(item);
    }
  }

  /**
   * The root held here is the user's, or a reply of the user's to it is held here. Known roots
   * are answered from {@link myThreads}; a root above {@link heldBefore} without a recorded own
   * reply is not; only the rest is scanned, once per root.
   */
  private async inMyThread(
    tx: Transaction,
    conversationId: string,
    rootId: string,
    self: string,
  ): Promise<boolean> {
    const known = this.myThreads.get(conversationId)?.get(rootId);
    if (known === true) return true;
    await tx.load([rootId]);
    const root = tx.message(rootId);
    if (root?.senderId === self) return true;
    for (const m of tx.dirtyMessages.values()) {
      if (m.parentId === rootId && m.senderId === self) return true;
    }
    if (known === false) return false;
    const before = this.heldBefore.get(conversationId);
    if (before === undefined || (root !== undefined && root.seq >= before)) return false;
    const replies = await this.storage.listThread(conversationId, rootId, {
      limit: OWN_REPLY_SCAN,
    });
    const mine = replies.some((m) => m.senderId === self);
    // The scan read the committed store: valid until a later commit records an own reply.
    this.noteMyThread(conversationId, rootId, mine);
    return mine;
  }

  private noteMyThread(conversationId: string, rootId: string, mine: boolean): void {
    let roots = this.myThreads.get(conversationId);
    if (roots === undefined) {
      roots = new Map();
      this.myThreads.set(conversationId, roots);
    }
    if (roots.size >= MY_THREADS_PER_CONVERSATION && !roots.has(rootId)) {
      // Bounded: the oldest entry goes (a Map keeps insertion order). Its root may hold an own
      // reply that is no longer recorded, so every root held now is scanned again when asked.
      const oldest = roots.keys().next();
      if (oldest.done !== true) roots.delete(oldest.value);
      const lastSeq = this.mirror.get(conversationId)?.lastSeq ?? 0n;
      const before = this.heldBefore.get(conversationId) ?? 0n;
      this.heldBefore.set(conversationId, maxBig(before, lastSeq));
    }
    if (mine || roots.get(rootId) !== true) roots.set(rootId, mine);
  }

  /** A page's `myReactions` envelope: exact sets at each message's rev ("Benim tepkim" 3). */
  private applyEnvelope(
    tx: Transaction,
    conversationId: string,
    messages: readonly ChatMessageRecord[],
    envelope: MyReactionsByMessage | undefined,
  ): void {
    if (envelope === undefined || envelope.size === 0) return;
    for (const message of messages) {
      const emojis = envelope.get(message.id);
      if (emojis === undefined) continue;
      const next = mergeFacts(
        tx.local(message.id),
        message.id,
        conversationId,
        completeSetFacts(emojis, message.rev),
      );
      if (next !== undefined) tx.putLocal(next);
    }
  }

  /**
   * Keep the unread index in step with a stored message. Every held message above the read cursor
   * is indexed, wherever it is held; {@link unreadExclusions} counts only the contiguous window's,
   * so a detached range the window later absorbs counts from then on.
   */
  private indexUnread(message: StoredMessage): void {
    const own = message.senderId === this.userId;
    if (message.parentId === undefined && !own) return;
    let index = this.unreadIndex.get(message.conversationId);
    if (index === undefined) {
      index = { replies: new Set(), own: new Set() };
      this.unreadIndex.set(message.conversationId, index);
    }
    const c = this.mirror.get(message.conversationId);
    if (c !== undefined && message.seq <= c.lastReadSeq) return;
    if (message.parentId !== undefined) index.replies.add(message.seq);
    if (own) index.own.add(message.seq);
  }

  /** Read the held messages above each read cursor once, after open. */
  private async buildUnreadIndex(conversations: readonly StoredConversation[]): Promise<void> {
    const touched: string[] = [];
    try {
      for (const c of conversations) {
        if (this.disposed) return;
        if (c.lastSeq <= c.lastReadSeq) continue;
        for (let after = c.lastReadSeq; ;) {
          const page = await this.storage.listMessages(c.id, {
            afterSeq: after,
            limit: PRUNE_PAGE,
          });
          for (const message of page) this.indexUnread(message);
          const last = page.at(-1);
          if (page.length < PRUNE_PAGE || last === undefined) break;
          after = last.seq;
        }
        touched.push(c.id);
      }
    } catch (error) {
      this.logger.warn('reading the unread index failed', { error });
    }
    if (touched.length > 0 && !this.disposed)
      this.emitSafe('changed', { conversations: touched, messages: [], removed: [] });
  }

  /**
   * A stub cannot tell its visibility frontier, so it may hold a message below it (a late frame
   * from before a removal and re-add). Such messages are dropped before the stub becomes a row.
   */
  private async pruneStub(tx: Transaction, row: SyncConversation): Promise<void> {
    const stub = tx.peek(row.id);
    if (stub === undefined || stub.synced || row.visibleFromSeq <= 1n) return;
    const pending = [...tx.dirtyMessages.values()].filter((m) => m.conversationId === row.id);
    const below = await this.storage.listMessages(row.id, {
      beforeSeq: row.visibleFromSeq,
      limit: 1,
    });
    if (below.length === 0 && pending.every((m) => m.seq >= row.visibleFromSeq)) return;
    const keep: StoredMessage[] = [];
    for (let afterSeq = row.visibleFromSeq - 1n; ;) {
      const page = await this.storage.listMessages(row.id, { afterSeq, limit: PRUNE_PAGE });
      keep.push(...page);
      const last = page.at(-1);
      if (page.length < PRUNE_PAGE || last === undefined) break;
      afterSeq = last.seq;
    }
    const copy = { ...stub, seqApplied: [...stub.seqApplied], revApplied: [...stub.revApplied] };
    tx.deleteConversation(row.id);
    tx.put(copy);
    for (const message of [...keep, ...pending]) {
      if (message.seq >= row.visibleFromSeq) tx.putMessage(message);
    }
  }

  private applySyncRow(
    tx: Transaction,
    row: SyncConversation,
    snapshot: SyncSnapshotRow | undefined,
    behind: Map<string, bigint>,
    restored: boolean,
  ): void {
    const current = tx.peek(row.id);
    if (current === undefined) {
      tx.put(rowFromSync(row, this.timers.now()));
      return;
    }
    // Rule 5 names the watermarks; the highest known values are checked too (stricter, never
    // contradicting it): a server restored below an applied span would otherwise leave a stale
    // message and a hole that no page can close. Compared with the state when the request left,
    // as events that arrived since may be newer than the response. Rule 6 (another `lineage`)
    // resets whatever the numbers say: they were given out again.
    const regressed =
      snapshot !== undefined &&
      (restored ||
        row.lastSeq < snapshot.seq ||
        row.lastRev < snapshot.rev ||
        row.lastSeq < snapshot.lastSeq ||
        row.lastRev < snapshot.lastRev);
    // A stub's visibility frontier is unknown (default 1), so only a synced row can be raised.
    const raised = current.synced && row.visibleFromSeq > current.visibleFromSeq;
    if (regressed || raised) {
      // Rules 5 and 6 (the server state went back, e.g. a restored database) or a raised visibility
      // frontier (removed and re-added without history): drop what is held and start over.
      this.logger.info('conversation state reset from /sync', {
        reason: regressed ? 'server-regressed' : 'visibility-raised',
      });
      tx.deleteConversation(row.id);
      // Another moment than before, also when the clock stands or went back.
      const now = Math.max(this.timers.now(), (current.heldSince ?? 0) + 1);
      const fresh = tx.put(rowFromSync(row, now));
      if (current.lastReceivedAt !== undefined) fresh.lastReceivedAt = current.lastReceivedAt;
      return;
    }
    // A stub keeps its cursors (counted from H = 0, so they claim only what it applied) and
    // becomes a normal row: the fills read whatever lies below its first event, and the rev
    // fill reads every change since its own Wr, so a held message is never left stale.
    const c = tx.edit(row.id);
    if (c === undefined) return;
    c.synced = true;
    c.heldSince ??= this.timers.now();
    copyServerFields(c, row);
    c.lastSeq = maxBig(c.lastSeq, row.lastSeq);
    c.lastRev = maxBig(c.lastRev, row.lastRev);
    c.lastReadSeq = maxBig(c.lastReadSeq, row.lastReadSeq);
    // The local cursor was ahead when the request left and the server's is still behind: a read
    // it never got (a move made while the request was out has its own MarkRead on the way).
    if (snapshot !== undefined && row.lastReadSeq < snapshot.lastReadSeq)
      behind.set(row.id, c.lastReadSeq);
    c.visibleFromSeq = row.visibleFromSeq;
    if (row.membersRev > c.membersRev) {
      c.membersRev = row.membersRev;
      c.membersStale = true;
    }
    // Rule 3: below the visibility frontier is history.
    raiseFrontier(c, row.visibleFromSeq - 1n);
    tx.fillNow.add(row.id);
  }

  private snapshot(): SyncSnapshot {
    const snapshot = new Map<string, SyncSnapshotRow>();
    for (const c of this.mirror.values()) {
      snapshot.set(c.id, {
        seq: c.seqWatermark,
        rev: c.revWatermark,
        lastSeq: c.lastSeq,
        lastRev: c.lastRev,
        lastReadSeq: c.lastReadSeq,
      });
    }
    return snapshot;
  }

  private endReplay(): void {
    const had = [...this.replaying];
    this.replaying.clear();
    this.replayGateTimer.clear();
    for (const id of had) this.checkHoles(id, false);
  }

  // ---------------------------------------------------------------------------------------
  // Reconciliation: GET /api/v1/sync (and the teams with it, "İpuçları (M3)")
  // ---------------------------------------------------------------------------------------

  private requestSync(delayMs: number, scope?: readonly string[] | 'full'): void {
    if (this.isDisposed()) return;
    if (scope !== undefined) this.mergeScope(scope);
    const deadline = Math.max(
      this.timers.now() + Math.max(0, Math.floor(delayMs)),
      this.catchUpNotBefore,
    );
    if (this.syncInFlight) {
      this.syncPendingDeadline =
        this.syncPendingDeadline === null ? deadline : Math.min(this.syncPendingDeadline, deadline);
      return;
    }
    if (this.syncTimer.armed && deadline >= this.syncDeadline) return;
    this.syncDeadline = deadline;
    this.syncTimer.arm(deadline - this.timers.now(), () => {
      this.syncDeadline = Number.POSITIVE_INFINITY;
      void this.runSync();
    });
  }

  private mergeScope(scope: readonly string[] | 'full'): void {
    const current = this.syncScope;
    if (current === 'full') return;
    if (scope === 'full') {
      this.syncScope = 'full';
      return;
    }
    for (const id of scope) current.add(id);
  }

  private async runSync(): Promise<void> {
    if (this.isDisposed()) return;
    if (this.timers.now() < this.catchUpNotBefore) {
      // Armed before a fill's 429 set the floor: not before the server's retryAfterMs.
      this.requestSync(0);
      return;
    }
    this.syncInFlight = true;
    // Only the waiters of this request: one that came while it was in flight waits for the next.
    const waiters = this.syncWaiters.splice(0);
    const scope = this.syncScope;
    this.syncScope = new Set();
    const snapshot = this.snapshot();
    const { opens } = this;
    let ok = false;
    try {
      const result = await this.api.sync();
      await this.applySync(result, snapshot, true);
      ok = true;
      this.syncedOpens = opens;
      this.syncFailures = 0;
      this.emitSafe('synced');
      const targets = scope === 'full' ? [...this.mirror.keys()] : [...scope];
      for (const id of targets) this.checkHoles(id, true);
    } catch (error) {
      if (this.isDisposed()) return;
      this.syncFailures += 1;
      this.noteRetryAfter(error);
      this.logger.warn('reconciliation failed; retrying', { attempt: this.syncFailures });
      this.emitSafe('error', error);
      this.mergeScope(scope === 'full' ? scope : [...scope]);
    } finally {
      this.syncInFlight = false;
      for (const waiter of waiters) waiter(ok);
    }
    if (this.isDisposed()) return;
    // Every `/sync` reads the teams too, with the same delay and coalescing ("İpuçları (M3)").
    if (ok) this.requestTeams(0);
    if (!ok) {
      this.requestSync(this.retryDelay(this.syncFailures));
    } else if (this.syncPendingDeadline !== null) {
      const deadline = this.syncPendingDeadline;
      this.syncPendingDeadline = null;
      this.requestSync(deadline - this.timers.now());
    }
    if (ok && this.connected) this.armPeriodic();
  }

  private requestTeams(delayMs: number): void {
    if (this.isDisposed() || this.teamsApi === undefined) return;
    if (this.level() < FEATURE_LEVEL_M3) return;
    const deadline = this.timers.now() + Math.max(0, Math.floor(delayMs));
    if (this.teamsTimer.armed && deadline >= this.teamsDeadline) return;
    this.teamsDeadline = deadline;
    this.teamsTimer.arm(deadline - this.timers.now(), () => {
      this.teamsDeadline = Number.POSITIVE_INFINITY;
      void this.runTeams().catch(() => undefined);
    });
  }

  private runTeams(): Promise<void> {
    if (this.teamsInFlight !== null) {
      this.teamsAgain = true;
      return this.teamsInFlight;
    }
    const api = this.teamsApi;
    if (api === undefined) return Promise.resolve();
    const run = (async (): Promise<void> => {
      try {
        const teams = await api.list();
        if (this.isDisposed()) return;
        this.teamList = teams;
        this.emitSafe('teams', teams);
      } finally {
        this.teamsInFlight = null;
        if (this.teamsAgain && !this.isDisposed()) {
          this.teamsAgain = false;
          this.requestTeams(0);
        }
      }
    })();
    this.teamsInFlight = run;
    return run;
  }

  private armPeriodic(): void {
    const { periodicSyncMinMs: min, periodicSyncMaxMs: max } = this.tuning;
    this.periodicTimer.arm(min + this.random() * (max - min), () => {
      this.requestSync(0);
    });
  }

  /** A `429` of `/sync` or of a fill: no catch-up read before its `retryAfterMs`. */
  private noteRetryAfter(error: unknown): void {
    if (!isYankiApiError(error) || error.status !== 429 || error.retryAfterMs === undefined) return;
    this.catchUpNotBefore = Math.max(
      this.catchUpNotBefore,
      this.timers.now() + Math.ceil(error.retryAfterMs),
    );
  }

  private retryDelay(attempt: number): number {
    const base = Math.min(
      this.tuning.retryMaxMs,
      this.tuning.retryInitialMs * 2 ** Math.max(0, attempt - 1),
    );
    return base * (0.8 + 0.4 * this.random());
  }

  // ---------------------------------------------------------------------------------------
  // Hole fills over HTTP (rule 4)
  // ---------------------------------------------------------------------------------------

  /** Fill the holes of a conversation now (the loss audit's "usual fill", T12). */
  async fillNow(id: string): Promise<void> {
    const c = this.mirror.get(id);
    if (c === undefined || !this.hasHole(c)) return;
    for (;;) {
      const wait = this.catchUpNotBefore - this.timers.now();
      if (wait > 0) {
        await new Promise<void>((resolve) => this.timers.setTimeout(resolve, wait));
        if (this.isDisposed()) return;
      }
      await this.acquireFill();
      if (this.isDisposed()) {
        this.releaseFill();
        return;
      }
      // A 429 that set the floor while this waited for a fill slot sends it back to wait.
      if (this.timers.now() >= this.catchUpNotBefore) break;
      this.releaseFill();
    }
    try {
      await this.fillSeq(id);
      await this.fillRev(id);
    } catch (error) {
      this.noteRetryAfter(error);
      throw error;
    } finally {
      this.releaseFill();
    }
  }

  private hasHole(c: StoredConversation): boolean {
    return c.synced && (c.lastSeq > c.seqWatermark || c.lastRev > c.revWatermark);
  }

  private checkHoles(id: string, immediate: boolean, page = false): void {
    if (this.isDisposed()) return;
    const c = this.mirror.get(id);
    if (c === undefined || !this.hasHole(c)) {
      const state = this.fills.get(id);
      if (state !== undefined && !state.running) this.clearFill(id);
      return;
    }
    let state = this.fills.get(id);
    if (state === undefined) {
      state = { timer: new OneShotTimer(this.timers), running: false, again: false, attempt: 0 };
      this.fills.set(id, state);
    }
    if (state.running) {
      if (!page) state.again = true;
      return;
    }
    if (state.timer.armed && !immediate) return;
    this.armFill(id, state, immediate ? 0 : this.tuning.holeGraceMs);
  }

  private armFill(id: string, state: FillState, delayMs: number): void {
    state.timer.arm(Math.max(delayMs, this.catchUpNotBefore - this.timers.now()), () => {
      void this.runFill(id, state);
    });
  }

  private clearFill(id: string): void {
    const state = this.fills.get(id);
    if (state === undefined) return;
    state.timer.clear();
    this.fills.delete(id);
  }

  private async runFill(id: string, state: FillState): Promise<void> {
    if (this.isDisposed()) return;
    if (this.replaying.has(id)) {
      // The replay of this conversation is still coming; it closes the hole for free.
      this.armFill(id, state, this.tuning.holeGraceMs);
      return;
    }
    if (this.timers.now() < this.catchUpNotBefore) {
      // Armed before a 429 set the floor: not before the server's retryAfterMs.
      this.armFill(id, state, 0);
      return;
    }
    state.running = true;
    await this.acquireFill();
    if (this.isDisposed() || this.timers.now() < this.catchUpNotBefore) {
      // Another fill's 429 set the floor while this one waited for a fill slot: give the slot back.
      this.releaseFill();
      state.running = false;
      if (!this.isDisposed() && this.fills.get(id) === state) this.armFill(id, state, 0);
      return;
    }
    let retry = false;
    // The committed row is replaced, never mutated, so this keeps the watermarks of before.
    const before = this.mirror.get(id);
    try {
      await this.fillSeq(id);
      await this.fillRev(id);
      state.attempt = 0;
    } catch (error) {
      if (this.isDisposed()) {
        // Stopped meanwhile: the late page was refused, nothing to retry or report.
      } else if (isYankiApiError(error) && error.status === 404) {
        // Not a member any more: the reconciliation removes the conversation.
        this.requestSync(0);
      } else {
        state.attempt += 1;
        retry = true;
        this.noteRetryAfter(error);
        this.logger.warn('hole fill failed; retrying', { attempt: state.attempt });
        this.emitSafe('error', error);
      }
    } finally {
      this.releaseFill();
      state.running = false;
    }
    if (this.isDisposed() || this.fills.get(id) !== state) return;
    if (retry) {
      this.armFill(id, state, this.retryDelay(state.attempt));
      return;
    }
    const again = state.again;
    state.again = false;
    const c = this.mirror.get(id);
    // A pass that moved neither watermark is not repeated on a timer (it would poll without
    // end); a new event, a replay or the next `/sync` checks the hole again.
    const progressed =
      before === undefined ||
      c?.seqWatermark !== before.seqWatermark ||
      c.revWatermark !== before.revWatermark;
    if (c !== undefined && this.hasHole(c) && (progressed || again)) {
      this.armFill(id, state, again ? 0 : this.tuning.holeGraceMs);
    } else {
      this.fills.delete(id);
    }
  }

  private async fillSeq(id: string): Promise<void> {
    for (let guard = 0; guard < 10_000; guard += 1) {
      const c = this.mirror.get(id);
      if (c === undefined || !c.synced || c.lastSeq <= c.seqWatermark) return;
      const gap = c.lastSeq - c.seqWatermark;
      const query: HistoryQuery =
        gap > this.tuning.skipThreshold
          ? { limit: this.tuning.pageLimit }
          : { afterSeq: c.seqWatermark, limit: this.tuning.pageLimit };
      const page = await this.api.history(id, query);
      await this.applyHistoryPage(id, query, page);
      const after = this.mirror.get(id);
      if (after?.seqWatermark === c.seqWatermark) return; // no progress: never spin
    }
  }

  private async fillRev(id: string): Promise<void> {
    for (let guard = 0; guard < 10_000; guard += 1) {
      const c = this.mirror.get(id);
      if (c === undefined || !c.synced || c.lastRev <= c.revWatermark) return;
      const sinceRev = c.revWatermark;
      const page = await this.api.changes(id, sinceRev, this.tuning.pageLimit);
      await this.applyChangesPage(id, sinceRev, page);
      const after = this.mirror.get(id);
      if (after?.revWatermark === sinceRev) return;
    }
  }

  private acquireFill(): Promise<void> {
    if (this.activeFills < this.tuning.maxConcurrentFills) {
      this.activeFills += 1;
      return Promise.resolve();
    }
    return new Promise<void>((resolve) => {
      this.fillQueue.push(() => {
        this.activeFills += 1;
        resolve();
      });
    });
  }

  private releaseFill(): void {
    this.activeFills -= 1;
    this.fillQueue.shift()?.();
  }

  // ---------------------------------------------------------------------------------------
  // Plumbing
  // ---------------------------------------------------------------------------------------

  /** A method, so a check after an `await` is not narrowed away. */
  private isDisposed(): boolean {
    return this.disposed;
  }

  private emitSafe<K extends keyof SyncEngineEvents & string>(
    event: K,
    ...args: SyncEngineEvents[K]
  ): void {
    for (const cause of this.emitter.emit(event, ...args)) {
      this.logger.error('a sync engine listener threw', { event, cause });
    }
  }
}
