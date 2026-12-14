import {
  ACTIVITY_LOG_LIMIT,
  type ActivityQuery,
  type DetachedRange,
  type KvStore,
  type MessageMentions,
  type MessageQuery,
  type MessageSpan,
  type OutboxEntry,
  type ReactionGroup,
  type Storage,
  type StoredActivity,
  type StoredConversation,
  type StoredMessage,
  type StoredMessageLocal,
  type StoredOperation,
  type ValueSpan,
  type WriteBatch,
} from './Storage.js';

/**
 * In-memory {@link Storage}: the reference adapter of storage contract v3 and the store the unit
 * tests use. Zero dependencies, no platform API.
 *
 * A batch is validated first and then applied synchronously, so it is atomic and writes take
 * effect in call order. Rows are copied in and out. Nothing survives the process: `close()` and
 * `open()` keep the data of this instance, which is what a crash test needs (a new client on the
 * same instance sees exactly what was committed). For the same reason there is no schema upgrade
 * here: a memory store never holds data written by an older version.
 *
 * Reads scan the conversation's messages; this adapter is for tests and holds small stores. The
 * IndexedDB adapter answers the same reads from indexes.
 */
export class MemoryStorage implements Storage {
  private readonly kvData = new Map<string, string>();
  private readonly conversationData = new Map<string, StoredConversation>();
  private readonly messageData = new Map<string, StoredMessage>();
  /** `conversationId → seq (decimal) → message id`. */
  private readonly seqIndex = new Map<string, Map<string, string>>();
  private readonly outboxData = new Map<string, OutboxEntry>();
  private readonly localData = new Map<string, StoredMessageLocal>();
  private readonly operationData = new Map<string, StoredOperation>();
  private readonly activityData = new Map<string, StoredActivity>();

  readonly kv: KvStore = {
    get: (key) => Promise.resolve(this.kvData.get(key)),
    set: (key, value) => {
      this.kvData.set(key, value);
      return Promise.resolve();
    },
    delete: (key) => {
      this.kvData.delete(key);
      return Promise.resolve();
    },
    keys: (prefix) =>
      Promise.resolve(
        [...this.kvData.keys()].filter((key) => prefix === undefined || key.startsWith(prefix)),
      ),
  };

  open(): Promise<void> {
    return Promise.resolve();
  }

  close(): Promise<void> {
    return Promise.resolve();
  }

  clear(): Promise<void> {
    this.conversationData.clear();
    this.messageData.clear();
    this.seqIndex.clear();
    this.outboxData.clear();
    this.localData.clear();
    this.operationData.clear();
    this.activityData.clear();
    return Promise.resolve();
  }

  /** Everything goes, the key/value area included; the instance stays usable (empty). */
  async destroy(): Promise<void> {
    await this.clear();
    this.kvData.clear();
  }

  write(batch: WriteBatch): Promise<void> {
    try {
      this.validate(batch);
    } catch (error) {
      return Promise.reject(error instanceof Error ? error : new Error(String(error)));
    }
    for (const id of batch.deleteConversations ?? []) this.deleteConversation(id);
    for (const span of batch.deleteMessageSpans ?? []) this.deleteSpan(span);
    for (const conversation of batch.putConversations ?? []) {
      this.conversationData.set(conversation.id, copyConversation(conversation));
    }
    for (const message of batch.putMessages ?? []) {
      const previous = this.messageData.get(message.id);
      if (previous !== undefined) this.unindex(previous);
      this.messageData.set(message.id, copyMessage(message));
      this.index(message);
    }
    for (const id of batch.deleteMessageLocals ?? []) this.localData.delete(id);
    for (const local of batch.putMessageLocals ?? []) {
      this.localData.set(local.id, copyMessageLocal(local));
    }
    for (const clientMsgId of batch.deleteOutbox ?? []) this.outboxData.delete(clientMsgId);
    for (const entry of batch.putOutbox ?? []) {
      this.outboxData.set(entry.clientMsgId, copyOutboxEntry(entry));
    }
    for (const opId of batch.deleteOperations ?? []) this.operationData.delete(opId);
    for (const operation of batch.putOperations ?? []) {
      this.operationData.set(operation.opId, copyOperation(operation));
    }
    for (const messageId of batch.deleteActivity ?? []) this.activityData.delete(messageId);
    for (const item of batch.putActivity ?? []) {
      this.activityData.set(item.messageId, { ...item });
    }
    this.boundActivity();
    return Promise.resolve();
  }

  getConversation(id: string): Promise<StoredConversation | undefined> {
    const row = this.conversationData.get(id);
    return Promise.resolve(row === undefined ? undefined : copyConversation(row));
  }

  listConversations(): Promise<StoredConversation[]> {
    return Promise.resolve([...this.conversationData.values()].map(copyConversation));
  }

  getMessages(ids: readonly string[]): Promise<(StoredMessage | undefined)[]> {
    return Promise.resolve(
      ids.map((id) => {
        const row = this.messageData.get(id);
        return row === undefined ? undefined : copyMessage(row);
      }),
    );
  }

  listMessages(conversationId: string, query: MessageQuery): Promise<StoredMessage[]> {
    return this.window(
      conversationId,
      query,
      query.roots === true ? (row) => row.parentId === undefined : () => true,
    );
  }

  listOutbox(): Promise<OutboxEntry[]> {
    return Promise.resolve(
      [...this.outboxData.values()].map(copyOutboxEntry).sort((a, b) => a.order - b.order),
    );
  }

  listThread(
    conversationId: string,
    rootId: string,
    query: MessageQuery,
  ): Promise<StoredMessage[]> {
    return this.window(conversationId, query, (row) => row.parentId === rootId);
  }

  getMessageLocals(ids: readonly string[]): Promise<(StoredMessageLocal | undefined)[]> {
    return Promise.resolve(
      ids.map((id) => {
        const row = this.localData.get(id);
        return row === undefined ? undefined : copyMessageLocal(row);
      }),
    );
  }

  listOperations(): Promise<StoredOperation[]> {
    return Promise.resolve(
      [...this.operationData.values()].map(copyOperation).sort((a, b) => a.order - b.order),
    );
  }

  listActivity(query: ActivityQuery): Promise<StoredActivity[]> {
    const limit = Math.max(0, Math.floor(query.limit));
    const { beforeOrder } = query;
    return Promise.resolve(
      [...this.activityData.values()]
        .filter((item) => beforeOrder === undefined || item.order < beforeOrder)
        .sort((a, b) => b.order - a.order)
        .slice(0, limit)
        .map((item) => ({ ...item })),
    );
  }

  /** The window rules of {@link MessageQuery} over the messages `include` accepts. */
  private window(
    conversationId: string,
    query: MessageQuery,
    include: (row: StoredMessage) => boolean,
  ): Promise<StoredMessage[]> {
    if (query.afterSeq !== undefined && query.beforeSeq !== undefined) {
      return Promise.reject(new RangeError('listMessages: afterSeq and beforeSeq are exclusive'));
    }
    const index = this.seqIndex.get(conversationId);
    if (index === undefined) return Promise.resolve([]);
    const rows: StoredMessage[] = [];
    for (const id of index.values()) {
      const row = this.messageData.get(id);
      if (row === undefined || !include(row)) continue;
      if (query.afterSeq !== undefined && row.seq <= query.afterSeq) continue;
      if (query.beforeSeq !== undefined && row.seq >= query.beforeSeq) continue;
      rows.push(row);
    }
    rows.sort((a, b) => (a.seq < b.seq ? -1 : a.seq > b.seq ? 1 : 0));
    const limit = Math.max(0, Math.floor(query.limit));
    const window =
      query.afterSeq !== undefined
        ? rows.slice(0, limit)
        : rows.slice(Math.max(0, rows.length - limit));
    return Promise.resolve(window.map(copyMessage));
  }

  private deleteConversation(id: string): void {
    this.conversationData.delete(id);
    const index = this.seqIndex.get(id);
    if (index !== undefined) {
      for (const messageId of index.values()) this.messageData.delete(messageId);
      this.seqIndex.delete(id);
    }
    for (const [messageId, local] of this.localData) {
      if (local.conversationId === id) this.localData.delete(messageId);
    }
    for (const [messageId, item] of this.activityData) {
      if (item.conversationId === id) this.activityData.delete(messageId);
    }
  }

  private deleteSpan(span: MessageSpan): void {
    const index = this.seqIndex.get(span.conversationId);
    if (index === undefined) return;
    for (const [seqText, messageId] of index) {
      const seq = BigInt(seqText);
      if (seq < span.from || seq > span.to) continue;
      index.delete(seqText);
      this.messageData.delete(messageId);
    }
  }

  /** Keeps the {@link ACTIVITY_LOG_LIMIT} items with the highest `order`. */
  private boundActivity(): void {
    const excess = this.activityData.size - ACTIVITY_LOG_LIMIT;
    if (excess <= 0) return;
    const oldest = [...this.activityData.values()].sort((a, b) => a.order - b.order);
    for (const item of oldest.slice(0, excess)) this.activityData.delete(item.messageId);
  }

  /**
   * Throws when applying `batch` would break the `(conversationId, seq)` uniqueness, against the
   * state the batch's deletes leave behind (deleted conversations and spans free their slots).
   */
  private validate(batch: WriteBatch): void {
    const deleted = new Set(batch.deleteConversations ?? []);
    const spans = batch.deleteMessageSpans ?? [];
    const owner = new Map<string, string>(); // `${conversationId}|${seq}` → message id
    const replaced = new Set<string>();
    for (const message of batch.putMessages ?? []) replaced.add(message.id);
    for (const message of batch.putMessages ?? []) {
      const key = `${message.conversationId}|${message.seq.toString()}`;
      const inBatch = owner.get(key);
      if (inBatch !== undefined && inBatch !== message.id) {
        throw new Error('write rejected: two messages share (conversationId, seq)');
      }
      owner.set(key, message.id);
      if (deleted.has(message.conversationId)) continue;
      if (
        spans.some(
          (span) =>
            span.conversationId === message.conversationId &&
            span.from <= message.seq &&
            message.seq <= span.to,
        )
      ) {
        continue;
      }
      const existing = this.seqIndex.get(message.conversationId)?.get(message.seq.toString());
      // An existing row keeps its slot unless this batch moves that very row elsewhere.
      if (existing !== undefined && existing !== message.id && !replaced.has(existing)) {
        throw new Error('write rejected: (conversationId, seq) already holds another message');
      }
    }
  }

  private index(message: StoredMessage): void {
    let index = this.seqIndex.get(message.conversationId);
    if (index === undefined) {
      index = new Map();
      this.seqIndex.set(message.conversationId, index);
    }
    index.set(message.seq.toString(), message.id);
  }

  private unindex(message: StoredMessage): void {
    const index = this.seqIndex.get(message.conversationId);
    if (index?.get(message.seq.toString()) === message.id) index.delete(message.seq.toString());
  }
}

function copySpans(spans: readonly ValueSpan[]): ValueSpan[] {
  return spans.map((span) => ({ from: span.from, to: span.to }));
}

function copyMentions(mentions: MessageMentions): MessageMentions {
  return { userIds: [...mentions.userIds], everyone: mentions.everyone };
}

function copyRanges(ranges: readonly DetachedRange[]): DetachedRange[] {
  return ranges.map((range) => ({ ...range }));
}

/** A deep copy of every nested value. */
export function copyConversation(row: StoredConversation): StoredConversation {
  const copy: StoredConversation = {
    ...row,
    seqApplied: copySpans(row.seqApplied),
    revApplied: copySpans(row.revApplied),
  };
  if (row.mentionBase !== undefined) copy.mentionBase = { ...row.mentionBase };
  if (row.mentionSeqs !== undefined) copy.mentionSeqs = [...row.mentionSeqs];
  if (row.detachedRanges !== undefined) copy.detachedRanges = copyRanges(row.detachedRanges);
  return copy;
}

function copyReactions(groups: readonly ReactionGroup[]): ReactionGroup[] {
  return groups.map((group) => ({ ...group, userIds: [...group.userIds] }));
}

export function copyMessage(row: StoredMessage): StoredMessage {
  const copy: StoredMessage = { ...row };
  if (row.mentions !== undefined) copy.mentions = copyMentions(row.mentions);
  if (row.reactions !== undefined) copy.reactions = copyReactions(row.reactions);
  if (row.attachments !== undefined) copy.attachments = row.attachments.map((a) => ({ ...a }));
  if (row.call !== undefined) copy.call = { ...row.call };
  return copy;
}

function copyMessageLocal(row: StoredMessageLocal): StoredMessageLocal {
  const copy: StoredMessageLocal = { ...row };
  if (row.threadBase !== undefined) copy.threadBase = { ...row.threadBase };
  if (row.myReactions !== undefined) copy.myReactions = row.myReactions.map((f) => ({ ...f }));
  return copy;
}

function copyOutboxEntry(row: OutboxEntry): OutboxEntry {
  const copy: OutboxEntry = { ...row };
  if (row.mentions !== undefined) copy.mentions = copyMentions(row.mentions);
  if (row.attachments !== undefined) copy.attachments = row.attachments.map((a) => ({ ...a }));
  return copy;
}

function copyOperation(row: StoredOperation): StoredOperation {
  const copy: StoredOperation = { ...row };
  if (row.mentions !== undefined) copy.mentions = copyMentions(row.mentions);
  return copy;
}
