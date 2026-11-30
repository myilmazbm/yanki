import { notImplemented, notImplementedAsync } from '../notImplemented.js';
import type {
  ActivityQuery,
  KvStore,
  MessageQuery,
  OutboxEntry,
  Storage,
  StoredConversation,
  StoredActivity,
  StoredMessage,
  StoredMessageLocal,
  StoredOperation,
  ValueSpan,
  WriteBatch,
} from './Storage.js';

/** The package that brings this adapter to storage contract v2 (docs/m3-plan.md §4). */
const V2_OWNER = 'm3-client-model';

/**
 * In-memory {@link Storage}: the reference adapter of storage contract v1 and the store the
 * unit tests use. The v2 members are stubs that refuse (`m3-client-model` fills them). Zero dependencies, no platform API.
 *
 * A batch is validated first and then applied synchronously, so it is atomic and writes take
 * effect in call order. Rows are copied in and out. Nothing survives the process: `close()` and
 * `open()` keep the data of this instance, which is what a crash test needs (a new client on the
 * same instance sees exactly what was committed).
 */
export class MemoryStorage implements Storage {
  private readonly kvData = new Map<string, string>();
  private readonly conversationData = new Map<string, StoredConversation>();
  private readonly messageData = new Map<string, StoredMessage>();
  /** `conversationId → seq (decimal) → message id`. */
  private readonly seqIndex = new Map<string, Map<string, string>>();
  private readonly outboxData = new Map<string, OutboxEntry>();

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
    return Promise.resolve();
  }

  destroy(): Promise<void> {
    return notImplementedAsync('MemoryStorage.destroy', V2_OWNER);
  }

  write(batch: WriteBatch): Promise<void> {
    try {
      if (
        batch.putMessageLocals !== undefined ||
        batch.deleteMessageLocals !== undefined ||
        batch.putOperations !== undefined ||
        batch.deleteOperations !== undefined ||
        batch.deleteMessageSpans !== undefined ||
        batch.putActivity !== undefined ||
        batch.deleteActivity !== undefined
      ) {
        notImplemented('MemoryStorage.write (v2 records)', V2_OWNER);
      }
      this.validate(batch);
    } catch (error) {
      return Promise.reject(error instanceof Error ? error : new Error(String(error)));
    }
    for (const id of batch.deleteConversations ?? []) {
      this.conversationData.delete(id);
      const index = this.seqIndex.get(id);
      if (index === undefined) continue;
      for (const messageId of index.values()) this.messageData.delete(messageId);
      this.seqIndex.delete(id);
    }
    for (const conversation of batch.putConversations ?? []) {
      this.conversationData.set(conversation.id, copyConversation(conversation));
    }
    for (const message of batch.putMessages ?? []) {
      const previous = this.messageData.get(message.id);
      if (previous !== undefined) this.unindex(previous);
      this.messageData.set(message.id, copyMessage(message));
      this.index(message);
    }
    for (const clientMsgId of batch.deleteOutbox ?? []) this.outboxData.delete(clientMsgId);
    for (const entry of batch.putOutbox ?? []) {
      this.outboxData.set(entry.clientMsgId, { ...entry });
    }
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
    if (query.roots !== undefined) {
      return notImplementedAsync('MemoryStorage.listMessages (roots)', V2_OWNER);
    }
    if (query.afterSeq !== undefined && query.beforeSeq !== undefined) {
      return Promise.reject(new RangeError('listMessages: afterSeq and beforeSeq are exclusive'));
    }
    const index = this.seqIndex.get(conversationId);
    if (index === undefined) return Promise.resolve([]);
    const rows: StoredMessage[] = [];
    for (const id of index.values()) {
      const row = this.messageData.get(id);
      if (row === undefined) continue;
      if (query.afterSeq !== undefined && row.seq <= query.afterSeq) continue;
      if (query.beforeSeq !== undefined && row.seq >= query.beforeSeq) continue;
      rows.push(row);
    }
    rows.sort((a, b) => (a.seq < b.seq ? -1 : a.seq > b.seq ? 1 : 0));
    const limit = Math.max(0, query.limit);
    const window =
      query.afterSeq !== undefined
        ? rows.slice(0, limit)
        : rows.slice(Math.max(0, rows.length - limit));
    return Promise.resolve(window.map(copyMessage));
  }

  listOutbox(): Promise<OutboxEntry[]> {
    return Promise.resolve(
      [...this.outboxData.values()].map((row) => ({ ...row })).sort((a, b) => a.order - b.order),
    );
  }

  listThread(
    _conversationId: string,
    _rootId: string,
    _query: MessageQuery,
  ): Promise<StoredMessage[]> {
    return notImplementedAsync('MemoryStorage.listThread', V2_OWNER);
  }

  getMessageLocals(_ids: readonly string[]): Promise<(StoredMessageLocal | undefined)[]> {
    return notImplementedAsync('MemoryStorage.getMessageLocals', V2_OWNER);
  }

  listOperations(): Promise<StoredOperation[]> {
    return notImplementedAsync('MemoryStorage.listOperations', V2_OWNER);
  }

  listActivity(_query: ActivityQuery): Promise<StoredActivity[]> {
    return notImplementedAsync('MemoryStorage.listActivity', V2_OWNER);
  }

  /** Throws when applying `batch` would break the `(conversationId, seq)` uniqueness. */
  private validate(batch: WriteBatch): void {
    const deleted = new Set(batch.deleteConversations ?? []);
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

/** A deep copy: the span arrays are the only nested values. */
export function copyConversation(row: StoredConversation): StoredConversation {
  return { ...row, seqApplied: copySpans(row.seqApplied), revApplied: copySpans(row.revApplied) };
}

export function copyMessage(row: StoredMessage): StoredMessage {
  return { ...row };
}
