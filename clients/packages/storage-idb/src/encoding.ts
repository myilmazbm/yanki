import type {
  ConversationRole,
  ConversationType,
  OutboxEntry,
  StoredConversation,
  StoredMessage,
  ValueSpan,
} from '@yanki/core';

/**
 * Row shapes as they live in IndexedDB, and the conversions to and from the contract records.
 *
 * `bigint` is not a valid IndexedDB key, and structured cloning of `bigint` values is not
 * something every engine this adapter targets (Chromium webview, WebKit, Gecko) has shipped for
 * the same length of time. So no `bigint` is stored as such:
 * - `seq` becomes {@link encodeSeqKey}: fixed-width hex of the value biased by 2^63, whose string
 *   order is the numeric order over the whole `int64` range. It is the second half of the unique
 *   `[conversationId+seqKey]` index that answers every message window query;
 * - every other `bigint` is a decimal string (never compared inside the database).
 *
 * The converters build every row field by field, so an absent optional field stays absent and
 * nothing the caller holds is shared with the store.
 */

const INT64_MIN = -(2n ** 63n);
const INT64_MAX = 2n ** 63n - 1n;
const BIAS = 2n ** 63n;
const SEQ_KEY_WIDTH = 16;

/** Sortable key of an `int64`; throws for a value outside the `int64` range. */
export function encodeSeqKey(value: bigint): string {
  if (value < INT64_MIN || value > INT64_MAX) {
    throw new RangeError('storage-idb: seq is outside the int64 range');
  }
  return (value + BIAS).toString(16).padStart(SEQ_KEY_WIDTH, '0');
}

export function decodeSeqKey(key: string): bigint {
  return BigInt(`0x${key}`) - BIAS;
}

/** Key bound for a query value: clamps to the `int64` range instead of throwing. */
export function seqKeyBound(value: bigint): string {
  return encodeSeqKey(value < INT64_MIN ? INT64_MIN : value > INT64_MAX ? INT64_MAX : value);
}

export const MIN_SEQ_KEY = encodeSeqKey(INT64_MIN);
export const MAX_SEQ_KEY = encodeSeqKey(INT64_MAX);

/** A span as `[from, to]` decimal strings. */
type SpanRow = [string, string];

export interface ConversationRow {
  id: string;
  synced: boolean;
  type?: ConversationType;
  role?: ConversationRole;
  title?: string;
  dmPeerId?: string;
  lastSeq: string;
  lastRev: string;
  lastReadSeq: string;
  visibleFromSeq: string;
  membersRev: string;
  lastMessageAt?: number;
  historyFrontier: string;
  seqWatermark: string;
  revWatermark: string;
  seqApplied: SpanRow[];
  revApplied: SpanRow[];
  lastReceivedAt?: number;
  membersStale: boolean;
}

export interface MessageRow {
  id: string;
  conversationId: string;
  seqKey: string;
  rev: string;
  senderId: string;
  clientMsgId: string;
  body: string;
  metadata: string;
  createdAt: number;
  deletedAt?: number;
}

/** Outbox rows carry no `bigint`; the row is a field-by-field copy of the entry. */
export type OutboxRow = OutboxEntry;

export interface KvRow {
  key: string;
  value: string;
}

function spansToRows(spans: readonly ValueSpan[]): SpanRow[] {
  return spans.map((span) => [span.from.toString(), span.to.toString()]);
}

function rowsToSpans(rows: readonly SpanRow[]): ValueSpan[] {
  return rows.map(([from, to]) => ({ from: BigInt(from), to: BigInt(to) }));
}

export function conversationToRow(c: StoredConversation): ConversationRow {
  const row: ConversationRow = {
    id: c.id,
    synced: c.synced,
    lastSeq: c.lastSeq.toString(),
    lastRev: c.lastRev.toString(),
    lastReadSeq: c.lastReadSeq.toString(),
    visibleFromSeq: c.visibleFromSeq.toString(),
    membersRev: c.membersRev.toString(),
    historyFrontier: c.historyFrontier.toString(),
    seqWatermark: c.seqWatermark.toString(),
    revWatermark: c.revWatermark.toString(),
    seqApplied: spansToRows(c.seqApplied),
    revApplied: spansToRows(c.revApplied),
    membersStale: c.membersStale,
  };
  if (c.type !== undefined) row.type = c.type;
  if (c.role !== undefined) row.role = c.role;
  if (c.title !== undefined) row.title = c.title;
  if (c.dmPeerId !== undefined) row.dmPeerId = c.dmPeerId;
  if (c.lastMessageAt !== undefined) row.lastMessageAt = c.lastMessageAt;
  if (c.lastReceivedAt !== undefined) row.lastReceivedAt = c.lastReceivedAt;
  return row;
}

export function rowToConversation(row: ConversationRow): StoredConversation {
  const c: StoredConversation = {
    id: row.id,
    synced: row.synced,
    lastSeq: BigInt(row.lastSeq),
    lastRev: BigInt(row.lastRev),
    lastReadSeq: BigInt(row.lastReadSeq),
    visibleFromSeq: BigInt(row.visibleFromSeq),
    membersRev: BigInt(row.membersRev),
    historyFrontier: BigInt(row.historyFrontier),
    seqWatermark: BigInt(row.seqWatermark),
    revWatermark: BigInt(row.revWatermark),
    seqApplied: rowsToSpans(row.seqApplied),
    revApplied: rowsToSpans(row.revApplied),
    membersStale: row.membersStale,
  };
  if (row.type !== undefined) c.type = row.type;
  if (row.role !== undefined) c.role = row.role;
  if (row.title !== undefined) c.title = row.title;
  if (row.dmPeerId !== undefined) c.dmPeerId = row.dmPeerId;
  if (row.lastMessageAt !== undefined) c.lastMessageAt = row.lastMessageAt;
  if (row.lastReceivedAt !== undefined) c.lastReceivedAt = row.lastReceivedAt;
  return c;
}

export function messageToRow(m: StoredMessage): MessageRow {
  const row: MessageRow = {
    id: m.id,
    conversationId: m.conversationId,
    seqKey: encodeSeqKey(m.seq),
    rev: m.rev.toString(),
    senderId: m.senderId,
    clientMsgId: m.clientMsgId,
    body: m.body,
    metadata: m.metadata,
    createdAt: m.createdAt,
  };
  if (m.deletedAt !== undefined) row.deletedAt = m.deletedAt;
  return row;
}

export function rowToMessage(row: MessageRow): StoredMessage {
  const m: StoredMessage = {
    id: row.id,
    conversationId: row.conversationId,
    seq: decodeSeqKey(row.seqKey),
    rev: BigInt(row.rev),
    senderId: row.senderId,
    clientMsgId: row.clientMsgId,
    body: row.body,
    metadata: row.metadata,
    createdAt: row.createdAt,
  };
  if (row.deletedAt !== undefined) m.deletedAt = row.deletedAt;
  return m;
}

export function outboxToRow(e: OutboxEntry): OutboxRow {
  const row: OutboxRow = {
    clientMsgId: e.clientMsgId,
    conversationId: e.conversationId,
    body: e.body,
    metadata: e.metadata,
    createdAt: e.createdAt,
    order: e.order,
    state: e.state,
  };
  if (e.error !== undefined) row.error = e.error;
  return row;
}

/** Rows come out of IndexedDB as fresh structured clones; the copy drops any stray key. */
export const rowToOutbox: (row: OutboxRow) => OutboxEntry = outboxToRow;
