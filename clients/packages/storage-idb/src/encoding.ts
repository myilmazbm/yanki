import type {
  ActivityKind,
  ChannelVisibility,
  ConversationRole,
  ConversationType,
  MessageMentions,
  NotifyLevel,
  OutboxEntry,
  OutboxState,
  ReactionGroup,
  StoredActivity,
  StoredConversation,
  StoredMessage,
  StoredMessageLocal,
  StoredOperation,
  StoredOperationKind,
  StoredOperationState,
  StoredAttachment,
  StoredCallCard,
  ValueSpan,
} from '@yanki/core';

/**
 * Row shapes as they live in IndexedDB, and the conversions to and from the contract records.
 *
 * `bigint` is not a valid IndexedDB key, and structured cloning of `bigint` values is not
 * something every engine this adapter targets (Chromium webview, WebKit, Gecko) has shipped for
 * the same length of time. So no `bigint` is stored as such:
 * - `seq` becomes {@link encodeSeqKey}: fixed-width hex of the value biased by 2^63, whose string
 *   order is the numeric order over the whole `int64` range. It is the last part of the unique
 *   `[conversationId+seqKey]` index that answers every message window query, and of the
 *   `[conversationId+threadKey+seqKey]` index that answers the root and thread windows;
 * - every other `bigint` is a decimal string (never compared inside the database).
 *
 * The converters build every row field by field, so an absent optional field stays absent and
 * nothing the caller holds is shared with the store (nested arrays are copied too).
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

/**
 * `threadKey` of a message row: the empty string for a message without `parentId` (a root or a
 * plain message), the root's id for a reply. Ids are never empty, so the two never collide.
 */
export const ROOT_THREAD_KEY = '';

/** A span as `[from, to]` decimal strings. */
type SpanRow = [string, string];

interface MentionsRow {
  userIds: string[];
  everyone: boolean;
}

interface DetachedRangeRow {
  from: string;
  to: string;
  usedAt: number;
}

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
  heldSince?: number;
  membersStale: boolean;
  // v2
  teamId?: string;
  visibility?: ChannelVisibility;
  general?: boolean;
  topic?: string;
  archived?: boolean;
  mentionCount?: number;
  lastEveryoneSeq?: string;
  muted?: boolean;
  notifyLevel?: NotifyLevel;
  mentionBase?: { count: number; seq: string };
  mentionSeqs?: string[];
  everyoneSeq?: string;
  detachedRanges?: DetachedRangeRow[];
  // v3
  joinedAt?: number;
}

/** v3: an attachment carries no `bigint` (its size is at most 128 MiB); stored as it is. */
export type AttachmentRow = StoredAttachment;

/** M5: a call card carries no `bigint`; stored as it is. */
export type CallCardRow = StoredCallCard;

export interface MessageRow {
  id: string;
  conversationId: string;
  seqKey: string;
  /** v2: {@link ROOT_THREAD_KEY} or `parentId`; derived, never read back. */
  threadKey: string;
  rev: string;
  senderId: string;
  clientMsgId: string;
  body: string;
  metadata: string;
  createdAt: number;
  deletedAt?: number;
  // v2
  parentId?: string;
  kind?: number;
  editedAt?: number;
  mentions?: MentionsRow;
  reactions?: ReactionGroup[];
  deletedByModerator?: boolean;
  // v3
  attachments?: AttachmentRow[];
  /** M5: the call card; added to v3 without an upgrade (a row written before has none). */
  call?: CallCardRow;
}

export interface MessageLocalRow {
  id: string;
  conversationId: string;
  threadBase?: { replyCount: number; lastReplySeq: string; lastReplyAt?: number };
  myReactions?: { emoji: string; reacted: boolean; rev: string }[];
  seenRev?: string;
}

export interface OutboxRow {
  clientMsgId: string;
  conversationId: string;
  body: string;
  metadata: string;
  createdAt: number;
  order: number;
  state: OutboxState;
  error?: string;
  // v2
  parentId?: string;
  mentions?: MentionsRow;
  transmitted?: boolean;
  // v3
  attachments?: AttachmentRow[];
}

export interface OperationRow {
  opId: string;
  kind: StoredOperationKind;
  conversationId: string;
  messageId?: string;
  clientMsgId?: string;
  body?: string;
  mentions?: MentionsRow;
  emoji?: string;
  createdAt: number;
  order: number;
  state: StoredOperationState;
  ackRev?: string;
  error?: string;
}

export interface ActivityRow {
  messageId: string;
  conversationId: string;
  seq: string;
  kind: ActivityKind;
  parentId?: string;
  senderId: string;
  createdAt: number;
  order: number;
  unseen?: true;
}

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

function copyMentions(m: MessageMentions | MentionsRow): MentionsRow {
  return { userIds: [...m.userIds], everyone: m.everyone };
}

function copyReactions(groups: readonly ReactionGroup[]): ReactionGroup[] {
  return groups.map((g) => ({ emoji: g.emoji, count: g.count, userIds: [...g.userIds] }));
}

/** Field by field, so an absent optional stays absent and no stray key is kept. */
function copyAttachments(list: readonly StoredAttachment[]): AttachmentRow[] {
  return list.map((a) => {
    const row: AttachmentRow = { id: a.id, name: a.name, mediaType: a.mediaType, size: a.size };
    if (a.width !== undefined) row.width = a.width;
    if (a.height !== undefined) row.height = a.height;
    if (a.placeholder !== undefined) row.placeholder = a.placeholder;
    if (a.state !== undefined) row.state = a.state;
    if (a.hasPreview !== undefined) row.hasPreview = a.hasPreview;
    return row;
  });
}

/** Field by field, like the attachments. */
function copyCallCard(card: StoredCallCard): CallCardRow {
  const row: CallCardRow = {
    callId: card.callId,
    kind: card.kind,
    outcome: card.outcome,
    startedAt: card.startedAt,
  };
  if (card.durationSeconds !== undefined) row.durationSeconds = card.durationSeconds;
  return row;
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
  if (c.heldSince !== undefined) row.heldSince = c.heldSince;
  if (c.teamId !== undefined) row.teamId = c.teamId;
  if (c.visibility !== undefined) row.visibility = c.visibility;
  if (c.general !== undefined) row.general = c.general;
  if (c.topic !== undefined) row.topic = c.topic;
  if (c.archived !== undefined) row.archived = c.archived;
  if (c.mentionCount !== undefined) row.mentionCount = c.mentionCount;
  if (c.lastEveryoneSeq !== undefined) row.lastEveryoneSeq = c.lastEveryoneSeq.toString();
  if (c.muted !== undefined) row.muted = c.muted;
  if (c.notifyLevel !== undefined) row.notifyLevel = c.notifyLevel;
  if (c.mentionBase !== undefined) {
    row.mentionBase = { count: c.mentionBase.count, seq: c.mentionBase.seq.toString() };
  }
  if (c.mentionSeqs !== undefined) row.mentionSeqs = c.mentionSeqs.map((s) => s.toString());
  if (c.everyoneSeq !== undefined) row.everyoneSeq = c.everyoneSeq.toString();
  if (c.detachedRanges !== undefined) {
    row.detachedRanges = c.detachedRanges.map((r) => ({
      from: r.from.toString(),
      to: r.to.toString(),
      usedAt: r.usedAt,
    }));
  }
  if (c.joinedAt !== undefined) row.joinedAt = c.joinedAt;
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
  if (row.heldSince !== undefined) c.heldSince = row.heldSince;
  if (row.teamId !== undefined) c.teamId = row.teamId;
  if (row.visibility !== undefined) c.visibility = row.visibility;
  if (row.general !== undefined) c.general = row.general;
  if (row.topic !== undefined) c.topic = row.topic;
  if (row.archived !== undefined) c.archived = row.archived;
  if (row.mentionCount !== undefined) c.mentionCount = row.mentionCount;
  if (row.lastEveryoneSeq !== undefined) c.lastEveryoneSeq = BigInt(row.lastEveryoneSeq);
  if (row.muted !== undefined) c.muted = row.muted;
  if (row.notifyLevel !== undefined) c.notifyLevel = row.notifyLevel;
  if (row.mentionBase !== undefined) {
    c.mentionBase = { count: row.mentionBase.count, seq: BigInt(row.mentionBase.seq) };
  }
  if (row.mentionSeqs !== undefined) c.mentionSeqs = row.mentionSeqs.map((s) => BigInt(s));
  if (row.everyoneSeq !== undefined) c.everyoneSeq = BigInt(row.everyoneSeq);
  if (row.detachedRanges !== undefined) {
    c.detachedRanges = row.detachedRanges.map((r) => ({
      from: BigInt(r.from),
      to: BigInt(r.to),
      usedAt: r.usedAt,
    }));
  }
  if (row.joinedAt !== undefined) c.joinedAt = row.joinedAt;
  return c;
}

export function messageToRow(m: StoredMessage): MessageRow {
  const row: MessageRow = {
    id: m.id,
    conversationId: m.conversationId,
    seqKey: encodeSeqKey(m.seq),
    threadKey: m.parentId ?? ROOT_THREAD_KEY,
    rev: m.rev.toString(),
    senderId: m.senderId,
    clientMsgId: m.clientMsgId,
    body: m.body,
    metadata: m.metadata,
    createdAt: m.createdAt,
  };
  if (m.deletedAt !== undefined) row.deletedAt = m.deletedAt;
  if (m.parentId !== undefined) row.parentId = m.parentId;
  if (m.kind !== undefined) row.kind = m.kind;
  if (m.editedAt !== undefined) row.editedAt = m.editedAt;
  if (m.mentions !== undefined) row.mentions = copyMentions(m.mentions);
  if (m.reactions !== undefined) row.reactions = copyReactions(m.reactions);
  if (m.deletedByModerator !== undefined) row.deletedByModerator = m.deletedByModerator;
  if (m.attachments !== undefined) row.attachments = copyAttachments(m.attachments);
  if (m.call !== undefined) row.call = copyCallCard(m.call);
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
  if (row.parentId !== undefined) m.parentId = row.parentId;
  if (row.kind !== undefined) m.kind = row.kind;
  if (row.editedAt !== undefined) m.editedAt = row.editedAt;
  if (row.mentions !== undefined) m.mentions = copyMentions(row.mentions);
  if (row.reactions !== undefined) m.reactions = copyReactions(row.reactions);
  if (row.deletedByModerator !== undefined) m.deletedByModerator = row.deletedByModerator;
  if (row.attachments !== undefined) m.attachments = copyAttachments(row.attachments);
  if (row.call !== undefined) m.call = copyCallCard(row.call);
  return m;
}

export function messageLocalToRow(l: StoredMessageLocal): MessageLocalRow {
  const row: MessageLocalRow = { id: l.id, conversationId: l.conversationId };
  if (l.threadBase !== undefined) {
    row.threadBase = {
      replyCount: l.threadBase.replyCount,
      lastReplySeq: l.threadBase.lastReplySeq.toString(),
    };
    if (l.threadBase.lastReplyAt !== undefined) {
      row.threadBase.lastReplyAt = l.threadBase.lastReplyAt;
    }
  }
  if (l.myReactions !== undefined) {
    row.myReactions = l.myReactions.map((f) => ({
      emoji: f.emoji,
      reacted: f.reacted,
      rev: f.rev.toString(),
    }));
  }
  if (l.seenRev !== undefined) row.seenRev = l.seenRev.toString();
  return row;
}

export function rowToMessageLocal(row: MessageLocalRow): StoredMessageLocal {
  const l: StoredMessageLocal = { id: row.id, conversationId: row.conversationId };
  if (row.threadBase !== undefined) {
    l.threadBase = {
      replyCount: row.threadBase.replyCount,
      lastReplySeq: BigInt(row.threadBase.lastReplySeq),
    };
    if (row.threadBase.lastReplyAt !== undefined) {
      l.threadBase.lastReplyAt = row.threadBase.lastReplyAt;
    }
  }
  if (row.myReactions !== undefined) {
    l.myReactions = row.myReactions.map((f) => ({
      emoji: f.emoji,
      reacted: f.reacted,
      rev: BigInt(f.rev),
    }));
  }
  if (row.seenRev !== undefined) l.seenRev = BigInt(row.seenRev);
  return l;
}

/** Outbox rows carry no `bigint`; the row is a field-by-field copy of the entry. */
export function outboxToRow(e: OutboxEntry | OutboxRow): OutboxRow {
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
  if (e.parentId !== undefined) row.parentId = e.parentId;
  if (e.mentions !== undefined) row.mentions = copyMentions(e.mentions);
  if (e.transmitted !== undefined) row.transmitted = e.transmitted;
  if (e.attachments !== undefined) row.attachments = copyAttachments(e.attachments);
  return row;
}

/** Rows come out of IndexedDB as fresh structured clones; the copy drops any stray key. */
export const rowToOutbox: (row: OutboxRow) => OutboxEntry = outboxToRow;

export function operationToRow(o: StoredOperation): OperationRow {
  const row: OperationRow = {
    opId: o.opId,
    kind: o.kind,
    conversationId: o.conversationId,
    createdAt: o.createdAt,
    order: o.order,
    state: o.state,
  };
  if (o.messageId !== undefined) row.messageId = o.messageId;
  if (o.clientMsgId !== undefined) row.clientMsgId = o.clientMsgId;
  if (o.body !== undefined) row.body = o.body;
  if (o.mentions !== undefined) row.mentions = copyMentions(o.mentions);
  if (o.emoji !== undefined) row.emoji = o.emoji;
  if (o.ackRev !== undefined) row.ackRev = o.ackRev.toString();
  if (o.error !== undefined) row.error = o.error;
  return row;
}

export function rowToOperation(row: OperationRow): StoredOperation {
  const o: StoredOperation = {
    opId: row.opId,
    kind: row.kind,
    conversationId: row.conversationId,
    createdAt: row.createdAt,
    order: row.order,
    state: row.state,
  };
  if (row.messageId !== undefined) o.messageId = row.messageId;
  if (row.clientMsgId !== undefined) o.clientMsgId = row.clientMsgId;
  if (row.body !== undefined) o.body = row.body;
  if (row.mentions !== undefined) o.mentions = copyMentions(row.mentions);
  if (row.emoji !== undefined) o.emoji = row.emoji;
  if (row.ackRev !== undefined) o.ackRev = BigInt(row.ackRev);
  if (row.error !== undefined) o.error = row.error;
  return o;
}

export function activityToRow(a: StoredActivity): ActivityRow {
  const row: ActivityRow = {
    messageId: a.messageId,
    conversationId: a.conversationId,
    seq: a.seq.toString(),
    kind: a.kind,
    senderId: a.senderId,
    createdAt: a.createdAt,
    order: a.order,
  };
  if (a.parentId !== undefined) row.parentId = a.parentId;
  if (a.unseen === true) row.unseen = true;
  return row;
}

export function rowToActivity(row: ActivityRow): StoredActivity {
  const a: StoredActivity = {
    messageId: row.messageId,
    conversationId: row.conversationId,
    seq: BigInt(row.seq),
    kind: row.kind,
    senderId: row.senderId,
    createdAt: row.createdAt,
    order: row.order,
  };
  if (row.parentId !== undefined) a.parentId = row.parentId;
  if (row.unseen === true) a.unseen = true;
  return a;
}

/**
 * The v1 → v2 upgrade of one conversation row (docs/protocol.md "Depolama sürümü v2"; v2 → v3,
 * "Depolama sürümü v3", applies the same rule): the
 * cursors start as on a first load. A synced row gets `H = W = lastSeq` and `Wr = lastRev` (what
 * the engine writes for a fresh `/sync` row: nothing held, so the history below `H` is fetched by
 * the ordinary `loadOlder`, and the first reconciliation brings everything above); a stub claims
 * nothing (`0`). The applied spans (the hole records) are emptied; every other field stays.
 */
export function upgradeConversationRowToV2(row: ConversationRow): ConversationRow {
  const next: ConversationRow = { ...row, seqApplied: [], revApplied: [] };
  if (row.synced) {
    next.historyFrontier = row.lastSeq;
    next.seqWatermark = row.lastSeq;
    next.revWatermark = row.lastRev;
  } else {
    next.historyFrontier = '0';
    next.seqWatermark = '0';
    next.revWatermark = '0';
  }
  delete next.detachedRanges;
  return next;
}
