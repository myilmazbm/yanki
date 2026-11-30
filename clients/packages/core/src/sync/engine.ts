import type { Ack, ServerFrame, Welcome } from '@yanki/protocol/v1';
import { PresenceStatus } from '@yanki/protocol/v1';
import type { ChatApi } from '../api/client.js';
import { isYankiApiError } from '../api/errors.js';
import { messageFromProto } from '../api/message.js';
import type {
  ChangesPage,
  HistoryQuery,
  MessagePage,
  SyncConversation,
  SyncResult,
} from '../api/types.js';
import { createEmitter } from '../events.js';
import type { EventSubscriber } from '../events.js';
import type { Logger } from '../logger.js';
import { noopLogger } from '../logger.js';
import type {
  MessageQuery,
  OutboxEntry,
  Storage,
  StoredConversation,
  StoredMessage,
} from '../storage/Storage.js';
import { systemTimerHost } from '../time.js';
import type { TimerHost } from '../time.js';
import type { ResumeCursors } from '../ws/types.js';
import type { Cursor } from './cursor.js';
import { applyRange, applyValue, cursorOf, raiseTo } from './cursor.js';
import { OneShotTimer } from './timer.js';
import { Transaction } from './transaction.js';

/**
 * Timing and size knobs of the sync engine. The defaults are the protocol's numbers
 * (docs/protocol.md "İstemcinin imleçleri", "Uzlaşma ve jitter").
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
  membershipSyncJitterMs: number;
  periodicSyncMinMs: number;
  periodicSyncMaxMs: number;
  /** Conversations filled over HTTP at the same time. */
  maxConcurrentFills: number;
  /** Retry of a failed `/sync` or fill: first delay, doubling up to the maximum, ±20 %. */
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
  periodicSyncMinMs: 9 * 60_000,
  periodicSyncMaxMs: 11 * 60_000,
  maxConcurrentFills: 4,
  retryInitialMs: 1_000,
  retryMaxMs: 60_000,
  replayGateMs: 30_000,
  maxFramesPerWrite: 256,
  maxResumeConversations: 50,
};

export interface SyncEngineOptions {
  storage: Storage;
  api: ChatApi;
  timers?: TimerHost;
  random?: () => number;
  logger?: Logger;
  tuning?: Partial<SyncTuning>;
}

/** What one committed write changed. */
export interface SyncChange {
  /** Conversations whose row changed (created, updated or removed). */
  conversations: readonly string[];
  /** Conversations whose messages changed. */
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
  /** The store was cleared because another user signed in on this device. */
  reset: [];
  typing: [conversationId: string, userId: string];
  presence: [entries: readonly PresenceChange[]];
  /** A storage write or an HTTP call failed; the engine recovers by itself. */
  error: [error: unknown];
}

/** The cursors of a conversation when a `/sync` request left (rule 5 and removal need it). */
interface SyncSnapshotRow {
  seq: bigint;
  rev: bigint;
  lastSeq: bigint;
  lastRev: bigint;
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

const OWNER_KEY = 'yanki.sync.owner';
/** Rows `pruneStub` reads per page (well inside every adapter's `limit` range). */
const PRUNE_PAGE = 1_000;

function maxBig(a: bigint, b: bigint): bigint {
  return a > b ? a : b;
}

/** Conversations a batch of frames touches. */
function frameConversations(frames: readonly { frame: ServerFrame }[]): Set<string> {
  const ids = new Set<string>();
  for (const { frame } of frames) {
    const body = frame.body;
    if (body.case === 'messageAppended' || body.case === 'messageChanged') {
      if (body.value.message !== undefined)
        ids.add(body.value.message.conversationId.toLowerCase());
    } else if (body.case === 'readUpdated' || body.case === 'membershipChanged') {
      ids.add(body.value.conversationId.toLowerCase());
    } else if (body.case === 'replayComplete') {
      for (const cursor of body.value.cursors) ids.add(cursor.conversationId.toLowerCase());
    }
  }
  return ids;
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

function sameMessage(a: StoredMessage, b: StoredMessage): boolean {
  return (
    a.id === b.id &&
    a.conversationId === b.conversationId &&
    a.seq === b.seq &&
    a.rev === b.rev &&
    a.senderId === b.senderId &&
    a.clientMsgId === b.clientMsgId &&
    a.body === b.body &&
    a.metadata === b.metadata &&
    a.createdAt === b.createdAt &&
    a.deletedAt === b.deletedAt
  );
}

/** A fresh row from `/sync`: nothing held, so `H = W = lastSeq` and `Wr = lastRev` (rule 2). */
function rowFromSync(row: SyncConversation): StoredConversation {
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
  };
  copyServerFields(c, row);
  return c;
}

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
}

/**
 * The single write path of the client (docs/client-core.md "Sync motoru").
 *
 * Every state change — a WebSocket event, an HTTP page, an `Ack`, an outbox change — is a task
 * in one FIFO queue. A task computes its effect against a {@link Transaction} and the result is
 * committed with ONE atomic storage write; the in-memory mirror of the conversations changes
 * only after that write resolved. Consecutive frames are applied together in one write. HTTP
 * calls never run inside the queue, so a slow server cannot hold back the live events.
 *
 * Rules implemented here (docs/protocol.md): the contiguous watermarks with stored holes, the
 * rev rule, authoritative reads, the visibility frontier, the skip of a large gap, resume and
 * `ReplayComplete`, `ResyncRequired`, `/sync` reconciliation with jitter and coalescing, removal
 * of conversations the user left, and the server-went-backwards reset (rule 5).
 */
export class SyncEngine implements EventSubscriber<SyncEngineEvents> {
  private readonly storage: Storage;
  private readonly api: ChatApi;
  private readonly timers: TimerHost;
  private readonly random: () => number;
  private readonly logger: Logger;
  private readonly tuning: SyncTuning;
  private readonly emitter = createEmitter<SyncEngineEvents>();

  /** Committed conversations: the store as of the last resolved write. */
  private readonly mirror = new Map<string, StoredConversation>();
  /** `clientMsgId → conversationId` of the committed outbox. */
  private readonly outboxIndex = new Map<string, string>();
  private userId: string | null = null;
  private opened = false;
  private disposed = false;

  private readonly tasks: Task[] = [];
  private draining = false;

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

  // Reconciliation
  private readonly syncTimer: OneShotTimer;
  private syncDeadline = Number.POSITIVE_INFINITY;
  private syncInFlight = false;
  private syncPendingDeadline: number | null = null;
  private syncScope: Set<string> | 'full' = new Set();
  private syncFailures = 0;
  private readonly periodicTimer: OneShotTimer;
  private readonly syncWaiters: (() => void)[] = [];

  // Hole fills
  private readonly fills = new Map<string, FillState>();
  private activeFills = 0;
  private readonly fillQueue: (() => void)[] = [];

  constructor(options: SyncEngineOptions) {
    this.storage = options.storage;
    this.api = options.api;
    this.timers = options.timers ?? systemTimerHost;
    this.random = options.random ?? ((): number => Math.random());
    this.logger = options.logger ?? noopLogger;
    this.tuning = { ...DEFAULT_SYNC_TUNING, ...options.tuning };
    this.replayGateTimer = new OneShotTimer(this.timers);
    this.syncTimer = new OneShotTimer(this.timers);
    this.periodicTimer = new OneShotTimer(this.timers);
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
    const [conversations, outbox] = await Promise.all([
      this.storage.listConversations(),
      this.storage.listOutbox(),
    ]);
    this.mirror.clear();
    for (const conversation of conversations) this.mirror.set(conversation.id, conversation);
    this.outboxIndex.clear();
    for (const entry of outbox) this.outboxIndex.set(entry.clientMsgId, entry.conversationId);
    this.opened = true;
    this.emitSafe('changed', { conversations: [...this.mirror.keys()], messages: [], removed: [] });
    return outbox;
  }

  /** Stop every timer. The store is left as committed. */
  dispose(): void {
    this.disposed = true;
    this.connected = false;
    this.syncTimer.clear();
    this.periodicTimer.clear();
    this.replayGateTimer.clear();
    for (const state of this.fills.values()) state.timer.clear();
    this.fills.clear();
    for (const waiter of this.syncWaiters.splice(0)) waiter();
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

  listMessages(conversationId: string, query: MessageQuery): Promise<StoredMessage[]> {
    return this.storage.listMessages(conversationId, query);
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

  /** Route a server frame (the WebSocket client's `frame` event). */
  handleFrame(frame: ServerFrame): void {
    if (!this.opened || this.disposed) return;
    const body = frame.body;
    switch (body.case) {
      case 'messageAppended':
      case 'messageChanged':
      case 'readUpdated':
      case 'membershipChanged':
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
      // PLACEHOLDER (m3-contracts-protocol): the M3 events are ignored, like any frame a feature-level-2
      // client does not know, only so the switch covers the regenerated union; m3-client-engine replaces these cases.
      case 'ownReactionsUpdated':
      case 'conversationUpdated':
      case 'teamUpdated':
      case 'welcome':
      case 'pong':
      case 'ack':
      case 'error':
      case 'reconnect':
      case undefined:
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
    return this.enqueueOp((tx) => {
      for (const id of changes.delete ?? []) tx.deleteOutbox(id);
      for (const entry of changes.put ?? []) tx.putOutbox(entry);
    });
  }

  /**
   * Apply a `SendMessage` `Ack`: the message (body from the entry, id/seq/createdAt from the
   * Ack) and the removal of the outbox entry, in one write.
   */
  applySendAck(entry: OutboxEntry, ack: Ack): Promise<void> {
    return this.enqueueOp(async (tx) => {
      const id = ack.id.toLowerCase();
      await tx.load([id]);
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
      this.applyMessage(tx, message, 'appended', this.timers.now(), true);
      tx.deleteOutbox(entry.clientMsgId);
    });
  }

  /** Apply a `DeleteMessage` `Ack{id, rev}` (a source of the rev rule). */
  applyDeleteAck(conversationId: string, messageId: string, rev: bigint): Promise<void> {
    return this.enqueueOp(async (tx) => {
      const id = messageId.toLowerCase();
      await tx.load([id]);
      const c = tx.edit(conversationId);
      if (c === undefined || rev <= 0n) return;
      const existing = tx.message(id);
      if (existing !== undefined && rev >= existing.rev) {
        const deleted: StoredMessage = {
          ...existing,
          rev,
          body: '',
          metadata: '',
          deletedAt: existing.deletedAt ?? this.timers.now(),
        };
        if (!sameMessage(existing, deleted)) tx.putMessage(deleted);
      }
      c.lastRev = maxBig(c.lastRev, rev);
      // Applied only to a held message; otherwise the change event or a fill brings it.
      if (existing !== undefined) setRevCursor(c, applyValue(revCursor(c), rev));
    });
  }

  /** Move the local read cursor forward (never back, never past `lastSeq`). */
  markReadLocal(conversationId: string, seq: bigint): Promise<void> {
    return this.enqueueOp((tx) => {
      const current = tx.peek(conversationId);
      if (current === undefined) return;
      const target = seq < current.lastSeq ? seq : current.lastSeq;
      if (target <= current.lastReadSeq) return;
      const c = tx.edit(conversationId);
      if (c !== undefined) c.lastReadSeq = target;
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
   * (successfully or not); the fills it triggers may still be running.
   */
  reconcile(): Promise<void> {
    return new Promise<void>((resolve) => {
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

  // ---------------------------------------------------------------------------------------
  // Applying HTTP results (public so a fixture runner can feed scripted responses)
  // ---------------------------------------------------------------------------------------

  /** Apply a `/sync` response. `snapshot` is the watermark state when the request left. */
  applySync(result: SyncResult, snapshot: SyncSnapshot = this.snapshot()): Promise<void> {
    return this.enqueueOp(async (tx) => {
      const listed = new Set<string>();
      for (const row of result.conversations) {
        listed.add(row.id);
        await this.pruneStub(tx, row);
        this.applySyncRow(tx, row, snapshot.get(row.id));
      }
      // Removal only for conversations the request already knew: a stub created by an event
      // after the request left is newer than the response.
      for (const id of snapshot.keys()) {
        if (!listed.has(id) && tx.peek(id) !== undefined) tx.deleteConversation(id);
      }
    });
  }

  /** Apply one conversation row (a create or join response); removes nothing. */
  applyConversationRow(row: SyncConversation): Promise<void> {
    return this.applySync({ conversations: [row], serverTime: 0 }, new Map());
  }

  /** Apply a history page read with `query`. */
  applyHistoryPage(conversationId: string, query: HistoryQuery, page: MessagePage): Promise<void> {
    return this.enqueueOp(async (tx) => {
      await tx.load(page.messages.map((m) => m.id));
      const c = tx.edit(conversationId) ?? tx.createStub(conversationId);
      for (const message of page.messages) {
        if (message.conversationId !== conversationId) continue;
        this.applyMessageState(tx, c, message);
      }
      const { rangeFrom: from, rangeTo: to } = page;
      if (from > to) return;
      c.lastSeq = maxBig(c.lastSeq, to);
      if (query.afterSeq !== undefined) {
        // The range starts above `afterSeq + 1` only because of the visibility frontier
        // (rule 2): what lies below it is history, not a hole.
        if (from > query.afterSeq + 1n && query.afterSeq <= c.seqWatermark) {
          raiseFrontier(c, from - 1n);
        }
      } else {
        // `beforeSeq` or the latest page. Contiguous with the frontier: the frontier moves
        // down. The latest page above the watermark is the skip of a large gap (rule 4): its
        // lower end becomes the frontier and the gap becomes history.
        if (to >= c.historyFrontier && from - 1n < c.historyFrontier) {
          c.historyFrontier = from - 1n;
        } else if (query.beforeSeq === undefined && from - 1n > c.seqWatermark) {
          raiseFrontier(c, from - 1n);
        }
      }
      setSeqCursor(c, applyRange(seqCursor(c), from, to));
    });
  }

  /** Apply a change page read with `sinceRev`. */
  applyChangesPage(conversationId: string, sinceRev: bigint, page: ChangesPage): Promise<void> {
    return this.enqueueOp(async (tx) => {
      await tx.load(page.changes.map((m) => m.id));
      const c = tx.edit(conversationId) ?? tx.createStub(conversationId);
      for (const message of page.changes) {
        if (message.conversationId !== conversationId) continue;
        this.applyMessageState(tx, c, message);
      }
      const from = sinceRev + 1n;
      const to = page.rangeToRev;
      if (from > to) return;
      c.lastRev = maxBig(c.lastRev, to);
      setRevCursor(c, applyRange(revCursor(c), from, to));
    });
  }

  // ---------------------------------------------------------------------------------------
  // The queue
  // ---------------------------------------------------------------------------------------

  private enqueueOp(run: (tx: Transaction) => Promise<void> | void): Promise<void> {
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
    }
  }

  private failed(error: unknown): void {
    this.logger.warn('a sync engine write failed', { error });
    this.emitSafe('error', error);
  }

  private async commit(tx: Transaction): Promise<void> {
    if (tx.empty) {
      if (tx.needSync) this.requestSync(this.random() * this.tuning.membershipSyncJitterMs);
      return;
    }
    await this.storage.write(tx.toBatch());
    // Committed: the mirror follows.
    const removed: string[] = [];
    for (const id of tx.deleted) {
      // Replay frames applied before the reset or removal are gone with it.
      this.distrustReplay(id);
      if (!tx.drafts.has(id)) removed.push(id);
      this.mirror.delete(id);
      this.clearFill(id);
    }
    for (const [id, draft] of tx.drafts) this.mirror.set(id, draft);
    // Only entries this write removed: the own event and the Ack of one send both delete it,
    // and the second must not report it resolved again.
    const resolved = [...tx.outboxDelete].filter((id) => this.outboxIndex.has(id));
    for (const id of tx.outboxDelete) this.outboxIndex.delete(id);
    for (const [id, entry] of tx.outboxPut) this.outboxIndex.set(id, entry.conversationId);
    const conversations = [...new Set([...tx.drafts.keys(), ...tx.deleted])];
    if (resolved.length > 0) this.emitSafe('outboxResolved', resolved);
    if (conversations.length > 0 || tx.messagesChanged.size > 0) {
      this.emitSafe('changed', {
        conversations,
        messages: [...tx.messagesChanged],
        removed,
      });
    }
    if (tx.needSync) this.requestSync(this.random() * this.tuning.membershipSyncJitterMs);
    for (const id of tx.drafts.keys()) this.checkHoles(id, tx.fillNow.has(id));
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
      }
    }
    await tx.load(ids);
    for (const { frame, at, resume } of frames) {
      const body = frame.body;
      switch (body.case) {
        case 'messageAppended':
          if (body.value.message !== undefined) {
            this.applyMessage(tx, messageFromProto(body.value.message), 'appended', at);
          }
          break;
        case 'messageChanged':
          if (body.value.message !== undefined) {
            this.applyMessage(tx, messageFromProto(body.value.message), 'changed', at);
          }
          break;
        case 'readUpdated': {
          const id = body.value.conversationId.toLowerCase();
          const current = tx.peek(id);
          if (current !== undefined && body.value.lastReadSeq > current.lastReadSeq) {
            const c = tx.edit(id);
            if (c !== undefined) c.lastReadSeq = body.value.lastReadSeq;
          }
          break;
        }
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
        // PLACEHOLDER (m3-contracts-protocol): the M3 events are ignored, like any frame a feature-level-2
        // client does not know, only so the switch covers the regenerated union; m3-client-engine replaces these cases.
        case 'ownReactionsUpdated':
        case 'conversationUpdated':
        case 'teamUpdated':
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

  /** Apply one message event (or an Ack's message) to its conversation. */
  private applyMessage(
    tx: Transaction,
    message: StoredMessage,
    kind: 'appended' | 'changed',
    at: number,
    exact = false,
  ): void {
    const current = tx.peek(message.conversationId);
    // Below the visibility frontier (K7): a late frame from before a removal and re-add. The
    // member may not hold it; its seq and rev are history, never a hole.
    if (current?.synced === true && message.seq < current.visibleFromSeq) return;
    const known = tx.message(message.id) !== undefined;
    // A late MessageAppended for a history message (seq ≤ H) that is not held may carry a state
    // older than a change the rev watermark already covers (Wr starts at /sync's lastRev, rule
    // 2): it is not stored; the history page brings the current state. An Ack is exact.
    if (
      kind === 'appended' &&
      !exact &&
      !known &&
      current?.synced === true &&
      message.seq <= current.historyFrontier
    ) {
      return;
    }
    const c = tx.edit(message.conversationId) ?? tx.createStub(message.conversationId);
    this.applyMessageState(tx, c, message);
    if (kind === 'appended') {
      setSeqCursor(c, applyValue(seqCursor(c), message.seq));
      if (!known) c.lastReceivedAt = at;
      if (this.userId !== null && message.senderId === this.userId) {
        // docs/protocol.md "Gönderim": the sender's other devices advance the read cursor.
        if (message.seq > c.lastReadSeq) c.lastReadSeq = message.seq;
        if (this.outboxIndex.get(message.clientMsgId) === message.conversationId) {
          tx.deleteOutbox(message.clientMsgId);
        }
      }
    } else {
      setRevCursor(c, applyValue(revCursor(c), message.rev));
    }
  }

  /** The rev rule: a state applies only when its rev is not below the stored one. */
  private applyMessageState(tx: Transaction, c: StoredConversation, message: StoredMessage): void {
    const existing = tx.message(message.id);
    if (existing === undefined || message.rev >= existing.rev) {
      if (existing === undefined || !sameMessage(existing, message)) tx.putMessage(message);
    }
    c.lastSeq = maxBig(c.lastSeq, message.seq);
    c.lastRev = maxBig(c.lastRev, message.rev);
    if (message.createdAt > (c.lastMessageAt ?? 0)) c.lastMessageAt = message.createdAt;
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
  ): void {
    const current = tx.peek(row.id);
    if (current === undefined) {
      tx.put(rowFromSync(row));
      return;
    }
    // Rule 5 names the watermarks; the highest known values are checked too (stricter, never
    // contradicting it): a server restored below an applied span would otherwise leave a stale
    // message and a hole that no page can close. Compared with the state when the request left,
    // as events that arrived since may be newer than the response.
    const regressed =
      snapshot !== undefined &&
      (row.lastSeq < snapshot.seq ||
        row.lastRev < snapshot.rev ||
        row.lastSeq < snapshot.lastSeq ||
        row.lastRev < snapshot.lastRev);
    // A stub's visibility frontier is unknown (default 1), so only a synced row can be raised.
    const raised = current.synced && row.visibleFromSeq > current.visibleFromSeq;
    if (regressed || raised) {
      // Rule 5 (the server state went back, e.g. a restored database) or a raised visibility
      // frontier (removed and re-added without history): drop what is held and start over.
      this.logger.info('conversation state reset from /sync', {
        reason: regressed ? 'server-regressed' : 'visibility-raised',
      });
      tx.deleteConversation(row.id);
      const fresh = tx.put(rowFromSync(row));
      if (current.lastReceivedAt !== undefined) fresh.lastReceivedAt = current.lastReceivedAt;
      return;
    }
    // A stub keeps its cursors (counted from H = 0, so they claim only what it applied) and
    // becomes a normal row: the fills read whatever lies below its first event, and the rev
    // fill reads every change since its own Wr, so a held message is never left stale.
    const c = tx.edit(row.id);
    if (c === undefined) return;
    c.synced = true;
    copyServerFields(c, row);
    c.lastSeq = maxBig(c.lastSeq, row.lastSeq);
    c.lastRev = maxBig(c.lastRev, row.lastRev);
    c.lastReadSeq = maxBig(c.lastReadSeq, row.lastReadSeq);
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
  // Reconciliation: GET /api/v1/sync
  // ---------------------------------------------------------------------------------------

  private requestSync(delayMs: number, scope?: readonly string[] | 'full'): void {
    if (this.isDisposed()) return;
    if (scope !== undefined) this.mergeScope(scope);
    const deadline = this.timers.now() + Math.max(0, Math.floor(delayMs));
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
    this.syncInFlight = true;
    const scope = this.syncScope;
    this.syncScope = new Set();
    const snapshot = this.snapshot();
    let ok = false;
    try {
      const result = await this.api.sync();
      await this.applySync(result, snapshot);
      ok = true;
      this.syncFailures = 0;
      const targets = scope === 'full' ? [...this.mirror.keys()] : [...scope];
      for (const id of targets) this.checkHoles(id, true);
    } catch (error) {
      this.syncFailures += 1;
      this.logger.warn('reconciliation failed; retrying', { attempt: this.syncFailures });
      this.emitSafe('error', error);
      this.mergeScope(scope === 'full' ? scope : [...scope]);
    } finally {
      this.syncInFlight = false;
    }
    if (this.isDisposed()) return;
    for (const waiter of this.syncWaiters.splice(0)) waiter();
    if (!ok) {
      this.requestSync(this.retryDelay(this.syncFailures));
    } else if (this.syncPendingDeadline !== null) {
      const deadline = this.syncPendingDeadline;
      this.syncPendingDeadline = null;
      this.requestSync(deadline - this.timers.now());
    }
    if (ok && this.connected) this.armPeriodic();
  }

  private armPeriodic(): void {
    const { periodicSyncMinMs: min, periodicSyncMaxMs: max } = this.tuning;
    this.periodicTimer.arm(min + this.random() * (max - min), () => {
      this.requestSync(0);
    });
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

  private hasHole(c: StoredConversation): boolean {
    return c.synced && (c.lastSeq > c.seqWatermark || c.lastRev > c.revWatermark);
  }

  private checkHoles(id: string, immediate: boolean): void {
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
      state.again = true;
      return;
    }
    if (state.timer.armed && !immediate) return;
    this.armFill(id, state, immediate ? 0 : this.tuning.holeGraceMs);
  }

  private armFill(id: string, state: FillState, delayMs: number): void {
    state.timer.arm(delayMs, () => {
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
    state.running = true;
    await this.acquireFill();
    let retry = false;
    // The committed row is replaced, never mutated, so this keeps the watermarks of before.
    const before = this.mirror.get(id);
    try {
      await this.fillSeq(id);
      await this.fillRev(id);
      state.attempt = 0;
    } catch (error) {
      if (isYankiApiError(error) && error.status === 404) {
        // Not a member any more: the reconciliation removes the conversation.
        this.requestSync(0);
      } else {
        state.attempt += 1;
        retry = true;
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
