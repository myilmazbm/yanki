/**
 * Local persistence contract, version 1 (docs/client-core.md "Depolama sözleşmesi v1").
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

/** `dm`, `group` or `channel` (docs/protocol.md "HTTP API (M2)"). */
export type ConversationType = 'dm' | 'group' | 'channel';

/** The caller's role in a conversation. */
export type ConversationRole = 'member' | 'admin' | 'owner';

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
}

/**
 * One atomic write. Operations are applied in this order: `deleteConversations`,
 * `putConversations`, `putMessages`, `deleteOutbox`, `putOutbox`. A batch that would violate a
 * constraint (two messages with the same `(conversationId, seq)` but different ids) is rejected
 * as a whole and changes nothing.
 */
export interface WriteBatch {
  /** Removes the conversations and every message of theirs. Unknown ids are ignored. */
  deleteConversations?: readonly string[];
  /** Inserts or replaces by `id`. */
  putConversations?: readonly StoredConversation[];
  /** Inserts or replaces by `id`. */
  putMessages?: readonly StoredMessage[];
  /** Removes by `clientMsgId`. Unknown ids are ignored. */
  deleteOutbox?: readonly string[];
  /** Inserts or replaces by `clientMsgId`. */
  putOutbox?: readonly OutboxEntry[];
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
   * Drop every conversation, message and outbox entry, atomically (another user signed in).
   * The {@link KvStore} area is left alone: the signed-in session and the device id live there.
   */
  clear(): Promise<void>;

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
}
