/**
 * Local persistence contract, version 3 (docs/client-core.md "Depolama sözleşmesi v1";
 * docs/protocol.md "Depolama sürümü v2", "Depolama sürümü v3", docs/m3-plan.md T14, docs/m4-plan.md
 * T12). Version 2 adds optional fields (absent means the protocol's default), the message-local
 * records, thread reads, the operation queue, detached ranges (jump to a `seq`) and the Activity
 * log (docs/m3-plan.md P19 f, h); version 3 adds the attachments of a message and of a queued send
 * (M4) and the join moment of the `/sync` row. An adapter that opens an older store upgrades it by
 * the rule of {@link STORAGE_SCHEMA_VERSION}; one that finds a NEWER store refuses to open it with
 * {@link StorageNewerError} (the client asks the user and wipes it, T12).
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
 * v2", "Depolama sürümü v3"), applied by the adapter inside {@link Storage.open} as ONE atomic
 * store operation (an interrupted upgrade starts over at the next open): every stored message,
 * every {@link StoredMessageLocal}, every hole record and every detached range is deleted, and
 * every conversation's `H`, `W` and `Wr` are reset as on a first load (`historyFrontier`,
 * `seqWatermark`, `revWatermark` back to the initial values, `seqApplied`/`revApplied` empty); the
 * conversation rows (the last `/sync` rows), the outbox, the operations, the Activity items and the
 * {@link KvStore} stay. v3 (M4) applies the same rule: message state gained `attachments`, so a
 * held message is fetched again once. An older store is upgraded step by step (v1 → v2 → v3).
 */
export const STORAGE_SCHEMA_VERSION = 3;

/**
 * Thrown by {@link Storage.open} when the store on disk was written by a NEWER client (its schema
 * version is above {@link STORAGE_SCHEMA_VERSION}, typically after a server rollback, T12). The
 * adapter changed nothing. `pendingSends` is the number of queued sends the newer store holds, when
 * the adapter could count them without reading their shape (`undefined`: unknown); the client tells
 * the user that wiping the store loses them.
 */
export class StorageNewerError extends Error {
  override readonly name = 'StorageNewerError';
  constructor(readonly pendingSends?: number) {
    super('storage open rejected: the local schema is newer than this client');
  }
}

/**
 * `yanki.v1.AttachmentState` (docs/protocol.md "Dosya mesajı (T10)"): absent (0) = scanning,
 * 1 clean, 2 harmful, 3 could not be scanned, 4 not scanned. A value this client does not know is
 * kept as it came and shown as scanning (nothing is downloadable in it).
 */
export type AttachmentStateValue = number;

/**
 * One file of a message (`yanki.v1.Attachment`, docs/protocol.md "Dosya mesajı (T10)"). Every field
 * but `state` and `hasPreview` is fixed when the upload is opened. Part of the message state (the
 * `rev` rule): a scan result or a preview arrives as a new `rev`.
 */
export interface StoredAttachment {
  /** The upload's id; also the id of the download route. */
  id: string;
  /** The name the sender gave (1–100 UTF-16 units). Shown, never used as a path. */
  name: string;
  /** `type/subtype`, lower case, no parameters. */
  mediaType: string;
  /** Bytes (at most 128 MiB: a safe number). */
  size: number;
  /** An image's pixel size as the sender read it; both or neither, each 1–65,535. */
  width?: number;
  height?: number;
  /** The sender's blurhash (base83, 1–64). */
  placeholder?: string;
  /** Absent = scanning; see {@link AttachmentStateValue}. */
  state?: AttachmentStateValue;
  /**
   * "Has a preview": a clean or not-scanned thumbnail, the file neither harmful nor failed. The
   * preview route serves a not-scanned one only while the node allows unscanned downloads
   * (`Welcome.limits.unscannedDownloadAllowed`, K5); its 404 is final for the view.
   */
  hasPreview?: boolean;
}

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
 * The most detached ranges kept per conversation (docs/m3-plan.md P19 f). When a new range would
 * exceed it, the engine evicts the least recently used one in the same batch
 * ({@link WriteBatch.deleteMessageSpans} and the conversation row without it).
 */
export const MAX_DETACHED_RANGES = 8;

/**
 * A detached range (docs/m3-plan.md P19 f; `ChatClient.loadAround`): an authoritative `seq` range
 * read around a jump target (a search result, a reply to an old root, an Activity item) that does
 * not touch the live window. Every visible message with `from ≤ seq ≤ to` is held, exactly as for
 * the live window. It lies below the history frontier `H` (`to < H`; a target above `H` belongs to
 * the live window and records no range) and is not part of the contiguous watermark: it moves
 * neither `H`, `W`, `Wr` nor `seqApplied`, neither the read cursor nor the unread count.
 *
 * Its edges grow by pages in both directions (`ChatClient.loadAround` with the edge, newer and
 * older). Two ranges that touch or overlap (`a.to + 1 ≥ b.from`) are merged into one in the same
 * write. A range that reaches the live window (`to ≥ H`, by its own growth or because `loadOlder`
 * lowered `H`) is merged into it in that write: `H` becomes `min(H, from − 1)` and the range is
 * removed (every visible `seq` between is held, so `H < seq ≤ W` stays gapless).
 */
export interface DetachedRange {
  /** Lowest `seq` of the authoritative range. */
  from: bigint;
  /** Highest `seq`; `from ≤ to`. */
  to: bigint;
  /** Local time the range was last read or extended; the least recent one is evicted first. */
  usedAt: number;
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
  /**
   * Local time `/sync` started this row, or reset it (dropped what was held and started over).
   * While it is unchanged, `H` rose only by the skip of a large gap. Absent: a stub, or a row no
   * `/sync` has touched since the field exists.
   */
  heldSince?: number;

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

  // ---- v2: jump to a `seq` (docs/m3-plan.md P19 f).
  /**
   * The detached ranges, sorted by `from`, disjoint and non-touching, at most
   * {@link MAX_DETACHED_RANGES}; absent = none. Written only by the engine in the batch that stores
   * or evicts their messages. The v2 upgrade drops them with the messages.
   */
  detachedRanges?: DetachedRange[];

  // ---- v3: the M4 field of the `/sync` row (docs/protocol.md "`/sync` satırının M4 alanı").
  /** When the caller's current membership began (server time); absent = unknown (level < 4). */
  joinedAt?: number;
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

  // ---- v3 (M4, docs/protocol.md "Dosya mesajı (T10)"); absent = none.
  /** The files of a `MESSAGE_KIND_FILE` message, in the send's order; emptied by a delete. */
  attachments?: StoredAttachment[];

  // ---- M5 (docs/protocol.md "Arama kartı ve konuşmada süren arama (T10, T11)"); still v3, additive.
  /**
   * The card of a `MESSAGE_KIND_CALL` message. Absent when the source carried none: a deleted
   * card (a delete empties it, `kind` stays), or a row stored before this field existed (draw
   * such a row as a plain "call" line). The core turns no card into text.
   */
  call?: StoredCallCard;
}

/**
 * The card of an ended call (`yanki.v1.CallCard`): what the call was, never who read it. No
 * `bigint`, so it is stored as it is.
 */
export interface StoredCallCard {
  /** The call's id (lowercase); `GET /api/v1/calls/{id}` reads it. */
  callId: string;
  /** `yanki.v1.CallKind` value; 0 = a kind this build does not know (a later level). */
  kind: number;
  /** `yanki.v1.CallOutcome` value; 0 = an outcome this build does not know (a later level). */
  outcome: number;
  /** When the call started (server time); `0` when the source did not carry it. */
  startedAt: number;
  /** Seconds the call was active; absent when it never became active. */
  durationSeconds?: number;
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

  // ---- v3 (docs/protocol.md "Depolama sürümü v3")
  /**
   * The files of a file message, their full description (the completed uploads' attachment
   * objects): the send carries their ids and the sender's own row shows them before and after the
   * `Ack` in the same shape. A non-empty list makes the send an M4 request (level 4) whose body
   * may be empty.
   */
  attachments?: StoredAttachment[];
}

/** An operation of the queue other than a send (docs/protocol.md "İşlem kuyruğu (T14)"). */
export type StoredOperationKind = 'edit' | 'delete' | 'addReaction' | 'removeReaction';

/**
 * `pending`: queued, not answered yet. `acked`: an edit or reaction answered with `Ack{rev}` whose
 * state has not arrived; it is the pending layer (rule 7) until the stored `rev` reaches `ackRev`.
 * `failed`: no longer written. A permanent error removes the operation in the write that records
 * it (rule 5) and the app is told through `operationFailed`; a store written before that change
 * may still hold one, and it is no pending layer.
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
 * Kinds of an Activity item (docs/m3-plan.md P19 h): a message that mentions the user by name,
 * one that mentions everyone (K6), or a reply in a thread whose root is the user's or that holds a
 * reply of the user's. Which of them `muted` and `notifyLevel` allow: {@link StoredActivity}.
 */
export type ActivityKind = 'mention' | 'everyone' | 'threadReply';

/** The most Activity items kept on the device (P19 h); older items are dropped by the write. */
export const ACTIVITY_LOG_LIMIT = 500;

/**
 * One item of the Activity log (docs/m3-plan.md P19 h): a client-side, bounded log with no server
 * endpoint, deleted with the local data. The engine's single write path adds an item in the batch
 * that stores a message on this device for the FIRST time (no message with its id was held
 * before; a later state of a held message never adds one), when at that moment the message's `seq`
 * is above the conversation's read cursor, its sender is not the user, and one of the kinds
 * applies, checked in this order (one item per message, the first kind that applies):
 * 1. `mention`: `mentions.userIds` lists the user; always, whatever `muted` and `notifyLevel`;
 * 2. `everyone`: `mentions.everyone`, the conversation's `notifyLevel` is `all` or `mentions`
 *    (absent = `all`) AND the conversation is not `muted`;
 * 3. `threadReply`: the message is a reply (`parentId`) and the root held here is the user's, or a
 *    reply of the user's to the same root is held here; only when the conversation is not `muted`
 *    and its `notifyLevel` is not `none`.
 * The item keeps no message state: a view reads the message's current state (edited, deleted)
 * when it shows the item.
 */
export interface StoredActivity {
  /** The message id; one item per message. */
  messageId: string;
  conversationId: string;
  seq: bigint;
  kind: ActivityKind;
  /** The thread root of a `threadReply` (and of a mention inside a thread). */
  parentId?: string;
  senderId: string;
  /** The message's server creation time. */
  createdAt: number;
  /**
   * Log order: unique and increasing in the order items were added (the engine draws it like
   * {@link OutboxEntry.order}). Newest first = highest `order` first.
   */
  order: number;
  /**
   * "Passed unseen" (docs/m3-plan.md P20 (hc)), a reply's item only: this device's own read report
   * moved the cursor over the reply before the thread panel drew it here. The item reads unread
   * until the panel draws the reply or the user opens the item (`ChatClient.noteRepliesSeen`), or
   * the message is deleted or no longer mentions the user or everyone. Kept on this device only,
   * never sent; a cursor learned from another device sets none. `false` or absent: no mark (an
   * adapter may store either).
   */
  unseen?: boolean;
}

/** A page of the Activity log, newest first: the `limit` items with `order < beforeOrder`. */
export interface ActivityQuery {
  /** Absent: from the newest item. */
  beforeOrder?: number;
  /** A positive integer. */
  limit: number;
}

/** Removes the stored messages of one conversation with `from ≤ seq ≤ to`. */
export interface MessageSpan {
  conversationId: string;
  from: bigint;
  to: bigint;
}

/**
 * One atomic write. Operations are applied in this order: `deleteConversations`,
 * `deleteMessageSpans`, `putConversations`, `putMessages`, `deleteMessageLocals`,
 * `putMessageLocals`, `deleteOutbox`, `putOutbox`, `deleteOperations`, `putOperations`,
 * `deleteActivity`, `putActivity`, then the Activity bound (only the {@link ACTIVITY_LOG_LIMIT}
 * items with the highest `order` stay). A batch that would violate a constraint (two
 * messages with the same `(conversationId, seq)` but different ids) is rejected as a whole and
 * changes nothing.
 */
export interface WriteBatch {
  /**
   * Removes the conversations, every message of theirs, every {@link StoredMessageLocal} of
   * theirs and their Activity items. Outbox entries and operations stay. Unknown ids are ignored.
   */
  deleteConversations?: readonly string[];
  /**
   * v2. Removes the messages in these spans (an evicted detached range, P19 f); their
   * {@link StoredMessageLocal} records and Activity items stay. Spans that hold nothing are ignored.
   */
  deleteMessageSpans?: readonly MessageSpan[];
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
  /** v2. Removes Activity items by message id. Unknown ids are ignored. */
  deleteActivity?: readonly string[];
  /** v2. Inserts or replaces Activity items by message id (P19 h). */
  putActivity?: readonly StoredActivity[];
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
  /**
   * Open or migrate the underlying store. Safe to call more than once. Rejects with
   * {@link StorageNewerError} when the store was written by a newer schema; {@link Storage.destroy}
   * then removes it and a later `open()` creates an empty store.
   */
  open(): Promise<void>;
  close(): Promise<void>;
  /**
   * Drop every conversation, message, message-local record, outbox entry, operation and Activity
   * item, atomically (another user signed in). The {@link KvStore} area is left alone: the signed-in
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
  /** v2. A page of the Activity log, `order` descending (newest first, P19 h). */
  listActivity(query: ActivityQuery): Promise<StoredActivity[]>;
}
