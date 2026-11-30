/**
 * Local persistence contract, version 2 (docs/client-core.md "Depolama sözleşmesi v1";
 * docs/protocol.md "Depolama sürümü v2", docs/m3-plan.md T14). Version 2 adds optional fields
 * (absent means the protocol's default), the message-local records, thread reads and the
 * operation queue; an adapter that opens a version-1 store upgrades it by the rule of
 * {@link STORAGE_SCHEMA_VERSION}.
 *
 * The sync engine is the only writer. Every state change it makes reaches the store as ONE
 * {@link WriteBatch} through {@link Storage.write}, which an adapter applies atomically: either
 * every operation of the batch is durable or none is. That is what lets the engine apply a page
 * of events, advance the watermarks, record the holes and delete the outbox entries an `Ack`
 * resolved, all in one step, so a crash at any instant leaves a consistent store behind
 * (docs/m2-plan.md T11).
 *
 * Adapters are deliberately dumb: no merge rule lives here. The engine reads, decides (rev rule,
 * watermark rule) and writes the result. Adapters: `MemoryStorage` (reference, tests), the
 * IndexedDB adapter in `@yanki/storage-idb`. The conformance suite every adapter must pass is
 * `@yanki/core/storage-conformance`.
 *
 * Every `int64` of the protocol (`seq`, `rev`, the read cursor, the member set version) is a
 * `bigint`, so no value ever loses precision. Times are epoch milliseconds.
 */

/**
 * Simple string key/value area (session, device id, flags). Each call is atomic on its own.
 * Every writer owns its keys; {@link Storage.clear} never touches this area.
 */
export interface KvStore {
  get(key: string): Promise<string | undefined>;
  set(key: string, value: string): Promise<void>;
  delete(key: string): Promise<void>;
  /** Keys in arbitrary order, optionally filtered by prefix. */
  keys(prefix?: string): Promise<string[]>;
}

/**
 * The schema version this contract describes. Upgrade rule (docs/protocol.md "Depolama sürümü
 * v2"), applied by the adapter inside {@link Storage.open} as ONE atomic store operation (an
 * interrupted upgrade starts over at the next open): every stored message, every
 * {@link StoredMessageLocal} and every hole record is deleted, and every conversation's `H`, `W`
 * and `Wr` are reset as on a first load (`historyFrontier`, `seqWatermark`, `revWatermark` back
 * to the initial values, `seqApplied`/`revApplied` empty); the conversation rows (the last
 * `/sync` rows), the outbox, the operations and the {@link KvStore} stay. Every later version
 * that adds a field to message state follows the same rule.
 */
export const STORAGE_SCHEMA_VERSION = 2;

/** `dm`, `group` or `channel` (docs/protocol.md "HTTP API (M2)"). */
export type ConversationType = 'dm' | 'group' | 'channel';

/** The caller's role in a conversation. */
export type ConversationRole = 'member' | 'admin' | 'owner';

/** A channel's visibility (docs/protocol.md "Takımlar ve kanallar"). */
export type ChannelVisibility = 'public' | 'private';

/** A member's notification level; it never changes the counters. */
export type NotifyLevel = 'all' | 'mentions' | 'none';

/**
 * `mentions{userIds, everyone}` of a message (docs/protocol.md "Mention ve sayaçlar (T4)"): the
 * list as the sender wrote it, never filtered by the server. Ids are canonical (lowercase).
 */
export interface MessageMentions {
  userIds: string[];
  everyone: boolean;
}

/**
 * One entry of a message's reaction summary (docs/protocol.md "Reaksiyon (T3)"). `userIds` is a
 * subset in insertion order; the entry is complete exactly when `userIds.length === count`.
 */
export interface ReactionGroup {
  emoji: string;
  count: number;
  userIds: string[];
}

/**
 * A root's thread summary (docs/protocol.md "Thread (T1)"). Not part of the `rev` state: it merges
 * by its own rule (the higher `lastReplySeq` wins). `{}` on the wire is
 * `{replyCount: 0, lastReplySeq: 0n}`.
 */
export interface ThreadSummary {
  replyCount: number;
  lastReplySeq: bigint;
  /** Server time of the reply at `lastReplySeq`, when known. */
  lastReplyAt?: number;
}

/** An inclusive range `from ≤ value ≤ to` of `seq` or `rev` values. */
export interface ValueSpan {
  from: bigint;
  to: bigint;
}

/**
 * A conversation as this device knows it: the server's view (from `GET /api/v1/sync`, merged
 * with the live hints) and the client's own cursors (docs/protocol.md "İstemcinin imleçleri:
 * bitişik su işareti").
 */
export interface StoredConversation {
  id: string;
  /**
   * `false` for a stub: an event arrived for a conversation no `/sync` has listed yet. A stub
   * records what was applied, but its watermarks claim nothing until the next `/sync`
   * initialises them.
   */
  synced: boolean;
  /** Absent on a stub. */
  type?: ConversationType;
  /** Absent on a stub. */
  role?: ConversationRole;
  /** Group or channel title; absent for a DM or an untitled group. */
  title?: string;
  /** The other member of a DM. */
  dmPeerId?: string;

  /** Highest `seq` the client knows exists (from `/sync` or an event). */
  lastSeq: bigint;
  /** Highest `rev` the client knows exists. */
  lastRev: bigint;
  /** The caller's read cursor; the highest value wins. Unread = `lastSeq − lastReadSeq`. */
  lastReadSeq: bigint;
  /** The caller's visibility boundary (K7): no `seq` below it is ever visible. */
  visibleFromSeq: bigint;
  /** Version of the member set as last seen. */
  membersRev: bigint;
  /** Server time of the newest message, when known. */
  lastMessageAt?: number;

  /** `H`: the history frontier. `seq ≤ H` is history, never a hole. */
  historyFrontier: bigint;
  /** `W`: every visible `seq` with `H < seq ≤ W` has been applied. */
  seqWatermark: bigint;
  /** `Wr`: every change with `rev ≤ Wr` has been applied to the messages this device holds. */
  revWatermark: bigint;
  /**
   * Applied `seq` values above `W`, as sorted, disjoint, non-adjacent spans whose first one
   * starts above `W + 1`. The holes are the gaps between `W` and these spans.
   */
  seqApplied: ValueSpan[];
  /** The same for `rev` above `Wr`. */
  revApplied: ValueSpan[];
  /** Local time the newest message of this conversation was received; orders `Hello.since`. */
  lastReceivedAt?: number;
  /** A membership hint arrived whose `membersRev` is newer than the member list last read. */
  membersStale: boolean;

  // ---- v2: the M3 fields of the `/sync` row (docs/protocol.md "HTTP API (M3)"); absent = default.
  /** The channel's team; absent when not a team channel. */
  teamId?: string;
  /** Team channels only. */
  visibility?: ChannelVisibility;
  /** `true`: the team's General channel (no stored title; the app shows its catalog name). */
  general?: boolean;
  topic?: string;
  /** `true`: archived; no writes are accepted. */
  archived?: boolean;
  /** The server's `mentionCount` of the last `/sync` row; absent = 0. */
  mentionCount?: number;
  /** The server's `lastEveryoneSeq` of the last `/sync` row; absent = none. */
  lastEveryoneSeq?: bigint;
  muted?: boolean;
  /** Absent = `all`. */
  notifyLevel?: NotifyLevel;

  // ---- v2: the client's counter state (docs/protocol.md "Mention ve sayaçlar (T4)").
  /**
   * The mention base `(B, Bs)`: from the `/sync` row `(mentionCount, lastSeq)` or a reset point
   * `(0, r)`, whichever has the larger second component (equal: `/sync`). Absent = `(0, 0)`.
   */
  mentionBase?: { count: number; seq: bigint };
  /**
   * `seq` of every message marked "mentions me" (first applied at `rev = 0`, lists this user, sent
   * by someone else) above the base's `seq`, ascending. The shown count is
   * `B + |{s ∈ mentionSeqs : s > Bs}|`; entries at or below `Bs` may be pruned.
   */
  mentionSeqs?: bigint[];
  /**
   * The client's part of the everyone indicator `E`: the highest `seq` first applied at `rev = 0`
   * with `everyone: true` and not sent by this user. `E = max(lastEveryoneSeq, everyoneSeq)`.
   */
  everyoneSeq?: bigint;
}

/** A message in its current state (the stored form of `yanki.v1.ChatMessage`). */
export interface StoredMessage {
  id: string;
  conversationId: string;
  /** Gapless per conversation, never changes. `(conversationId, seq)` is unique. */
  seq: bigint;
  /** Rev of the latest change applied; `0n` when never changed. The highest rev wins. */
  rev: bigint;
  senderId: string;
  clientMsgId: string;
  /** Empty once deleted. */
  body: string;
  /** JSON object text; empty when none or once deleted. */
  metadata: string;
  /** Server creation time; `0` when the source did not carry it. */
  createdAt: number;
  /** Set once the message is deleted (K5). */
  deletedAt?: number;

  // ---- v2: the M3 fields (docs/protocol.md "Mesaj nesnesinin M3 alanları"); absent = default.
  /** The thread root's id when this message is a reply. Never changes. */
  parentId?: string;
  /** `yanki.v1.MessageKind` value; absent (or 0) = a text message. An unknown value is kept. */
  kind?: number;
  /** Time of the last edit ("edited", K5). */
  editedAt?: number;
  mentions?: MessageMentions;
  /** The reaction summary; absent or empty = no reactions. */
  reactions?: ReactionGroup[];
  /** `true`: deleted by someone other than the sender (K5). */
  deletedByModerator?: boolean;
}

/**
 * "My reaction" for one emoji (docs/protocol.md "Benim tepkim"): whether the caller has reacted
 * with it, and the `rev` the fact holds at. The fact with the highest `rev` wins per emoji.
 */
export interface MyReactionFact {
  emoji: string;
  reacted: boolean;
  rev: bigint;
}

/**
 * What this device knows about one message beyond its stored state, kept whether or not the
 * message itself is held (a hint or a page may name a message the store does not hold). Deleted
 * with its conversation and by the v2 upgrade.
 */
export interface StoredMessageLocal {
  /** The message id. */
  id: string;
  conversationId: string;
  /** Thread base `S` of a root ("Thread (T1)" rule 1); absent = no base. */
  threadBase?: ThreadSummary;
  /** "My reaction" facts, one per emoji; absent or empty = unknown for every emoji. */
  myReactions?: MyReactionFact[];
  /** The highest `rev` this device has seen for the message from any source. */
  seenRev?: bigint;
}

/** Delivery state of an outbox entry. */
export type OutboxState = 'pending' | 'failed';

/**
 * A send that has not been acknowledged yet. Survives restarts: the entry is deleted only in
 * the same write that applies the `Ack`'s result (docs/protocol.md "Outbox kuralları").
 */
export interface OutboxEntry {
  /** Idempotency key; generated once, reused by every attempt. */
  clientMsgId: string;
  conversationId: string;
  body: string;
  /** JSON object text or empty. */
  metadata: string;
  /** Local time the user pressed send. */
  createdAt: number;
  /** Send order across the whole outbox; unique and increasing. */
  order: number;
  /** `failed` after a permanent error; the user may retry or discard it. */
  state: OutboxState;
  /** `yanki.v1.ErrorCode` name of the permanent error, when `failed`. */
  error?: string;

  // ---- v2 (docs/protocol.md "İşlem kuyruğu (T14)")
  /** The thread root when the send is a reply (an M3 request). */
  parentId?: string;
  /** The mention list; a non-empty one makes the send an M3 request. */
  mentions?: MessageMentions;
  /**
   * `true` once the frame may have been written to a socket (rule 3): an edit or delete made
   * before that rewrites or removes this entry; after it, a separate operation is queued (the
   * server keeps the original body of a resend, so rewriting a transmitted entry would lose the
   * edit). It is set to `true` in a durable write BEFORE the frame is first written to a socket,
   * never after. Absent counts as `true`: an entry kept by the v1→v2 upgrade may have been sent
   * before the restart (the upgrade may set it explicitly); a new v2 entry is written with
   * `false`.
   */
  transmitted?: boolean;
}

/** An operation of the queue other than a send (docs/protocol.md "İşlem kuyruğu (T14)"). */
export type StoredOperationKind = 'edit' | 'delete' | 'addReaction' | 'removeReaction';

/**
 * `pending`: queued, not answered yet. `acked`: an edit or reaction answered with `Ack{rev}` whose
 * state has not arrived; it is the pending layer (rule 7) until the stored `rev` reaches `ackRev`.
 * `failed`: a permanent error; the layer is gone and the user is told (rule 5).
 */
export type StoredOperationState = 'pending' | 'acked' | 'failed';

/**
 * An edit, delete or reaction in the operation queue. Survives restarts like an outbox entry.
 * Exactly one of `messageId` and `clientMsgId` is set: an operation on a send not acknowledged
 * yet names it by its `clientMsgId` until the send's `Ack` gives the id (rule 3).
 */
export interface StoredOperation {
  /** Local id (UUIDv7), generated once. */
  opId: string;
  kind: StoredOperationKind;
  conversationId: string;
  messageId?: string;
  clientMsgId?: string;
  /** `edit`: the new body. */
  body?: string;
  /** `edit`: the full new mention list (absent = the list becomes empty). */
  mentions?: MessageMentions;
  /** `addReaction`, `removeReaction`. */
  emoji?: string;
  /** Local time the user made the change. */
  createdAt: number;
  /** Queue order; drawn from the same increasing sequence as {@link OutboxEntry.order}. */
  order: number;
  state: StoredOperationState;
  /** `acked`: the `rev` of the operation's `Ack`. */
  ackRev?: bigint;
  /** `failed`: the `yanki.v1.ErrorCode` name. */
  error?: string;
}

/**
 * One atomic write. Operations are applied in this order: `deleteConversations`,
 * `putConversations`, `putMessages`, `deleteMessageLocals`, `putMessageLocals`, `deleteOutbox`,
 * `putOutbox`, `deleteOperations`, `putOperations`. A batch that would violate a constraint (two
 * messages with the same `(conversationId, seq)` but different ids) is rejected as a whole and
 * changes nothing.
 */
export interface WriteBatch {
  /**
   * Removes the conversations, every message of theirs and every {@link StoredMessageLocal} of
   * theirs. Outbox entries and operations stay. Unknown ids are ignored.
   */
  deleteConversations?: readonly string[];
  /** Inserts or replaces by `id`. */
  putConversations?: readonly StoredConversation[];
  /** Inserts or replaces by `id`. */
  putMessages?: readonly StoredMessage[];
  /** Removes by `clientMsgId`. Unknown ids are ignored. */
  deleteOutbox?: readonly string[];
  /** Inserts or replaces by `clientMsgId`. */
  putOutbox?: readonly OutboxEntry[];
  /** v2. Removes by message id. Unknown ids are ignored. */
  deleteMessageLocals?: readonly string[];
  /** v2. Inserts or replaces by message id. */
  putMessageLocals?: readonly StoredMessageLocal[];
  /** v2. Removes by `opId`. Unknown ids are ignored. */
  deleteOperations?: readonly string[];
  /** v2. Inserts or replaces by `opId`. */
  putOperations?: readonly StoredOperation[];
}

/**
 * A message window query. Results are always `seq` ascending.
 *
 * - `afterSeq`: the oldest `limit` messages with `seq > afterSeq`;
 * - `beforeSeq`: the newest `limit` messages with `seq < beforeSeq`;
 * - neither: the newest `limit` messages.
 *
 * Passing both is a caller error; adapters may reject it. `limit` is a positive integer of at
 * most 2^32 − 1 (the IndexedDB `count` range); callers that need more rows page with `afterSeq`.
 */
export interface MessageQuery {
  afterSeq?: bigint;
  beforeSeq?: bigint;
  limit: number;
  /**
   * v2: only messages without `parentId` (thread roots and plain messages), with the window rules
   * applied to those: the main timeline shows replies under their root ("Thread (T1)").
   */
  roots?: boolean;
}

/**
 * Everything a Yanki client persists locally.
 *
 * Guarantees every adapter gives (checked by the conformance suite):
 * - {@link Storage.write} is atomic; a rejected write changed nothing.
 * - A resolved write is durable against a crash of the tab or of the app/browser process. After
 *   an operating-system crash or a power loss the most recent writes may be missing, each one as
 *   a whole (an adapter need not flush every batch to disk). Cursors travel in the same batch as
 *   their rows, so such a loss only makes the engine fetch again; what cannot come back from the
 *   server is an outbox entry written in the last moments and not yet sent.
 * - Durability is prefix-closed across the whole store, {@link KvStore} included: what a crash
 *   loses is a suffix of the resolved calls (`write()`, `clear()`, `kv.set()`, `kv.delete()`).
 *   If a call that had resolved survives, every call that resolved before it survives too. The
 *   engine relies on it: it awaits `clear()` and only then records the store's owner in `kv`,
 *   so the owner never survives without the clear. An adapter therefore keeps `kv` in the same
 *   durable store as the rows (one database, one log) or gives the same guarantee another way.
 * - `write()` and `clear()` take effect in call order, also when the caller does not await
 *   between them. No order is defined between them and a {@link KvStore} call that is in flight
 *   at the same time (the caller did not await one before making the other): a caller that
 *   needs one awaits.
 * - A read issued after a write resolved sees it.
 * - Values are copied in and out: mutating an argument or a result never changes the store.
 * - `bigint` values round-trip exactly (the full `int64` range); absent optional fields stay
 *   absent.
 *
 * One engine per store: two engines writing the same underlying database (two tabs on one
 * IndexedDB database) are outside this contract; the web app keeps a second tab from opening
 * the store until M3.
 */
export interface Storage {
  readonly kv: KvStore;
  /** Open or migrate the underlying store. Safe to call more than once. */
  open(): Promise<void>;
  close(): Promise<void>;
  /**
   * Drop every conversation, message, message-local record, outbox entry and operation,
   * atomically (another user signed in). The {@link KvStore} area is left alone: the signed-in
   * session and the device id live there.
   */
  clear(): Promise<void>;
  /**
   * v2. Close the store and delete the underlying database with everything in it, the
   * {@link KvStore} area included (sign-out, a revoked session: docs/m3-plan.md T13, P18 b).
   * Resolves once the data is gone; a later {@link Storage.open} creates an empty store.
   */
  destroy(): Promise<void>;

  /** Apply one batch atomically. */
  write(batch: WriteBatch): Promise<void>;

  getConversation(id: string): Promise<StoredConversation | undefined>;
  /** Every conversation, in arbitrary order. */
  listConversations(): Promise<StoredConversation[]>;
  /** The messages with these ids, in the same order; `undefined` where none is stored. */
  getMessages(ids: readonly string[]): Promise<(StoredMessage | undefined)[]>;
  listMessages(conversationId: string, query: MessageQuery): Promise<StoredMessage[]>;
  /** Every outbox entry, `order` ascending. */
  listOutbox(): Promise<OutboxEntry[]>;

  /**
   * v2. The replies of a thread root held here (`parentId === rootId`), with the
   * {@link MessageQuery} window rules applied to those replies only; `seq` ascending.
   */
  listThread(conversationId: string, rootId: string, query: MessageQuery): Promise<StoredMessage[]>;
  /** v2. The records with these message ids, in the same order; `undefined` where none is stored. */
  getMessageLocals(ids: readonly string[]): Promise<(StoredMessageLocal | undefined)[]>;
  /** v2. Every operation, `order` ascending. */
  listOperations(): Promise<StoredOperation[]>;
}
