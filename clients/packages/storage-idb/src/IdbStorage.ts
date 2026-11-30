import { Dexie, type Table } from 'dexie';
import { YankiNotImplementedError } from '@yanki/core';
import type {
  ActivityQuery,
  KvStore,
  MessageQuery,
  OutboxEntry,
  Storage,
  StoredActivity,
  StoredConversation,
  StoredMessage,
  StoredMessageLocal,
  StoredOperation,
  WriteBatch,
} from '@yanki/core';
import {
  type ConversationRow,
  type KvRow,
  type MessageRow,
  type OutboxRow,
  MAX_SEQ_KEY,
  MIN_SEQ_KEY,
  conversationToRow,
  messageToRow,
  outboxToRow,
  rowToConversation,
  rowToMessage,
  rowToOutbox,
  seqKeyBound,
} from './encoding.js';

/** IndexedDB transaction durability hint (`IDBTransactionOptions.durability`). */
export type IdbDurability = 'default' | 'strict' | 'relaxed';

export interface IdbStorageOptions {
  /** Database name; one database per signed-in profile is the caller's choice. Default `yanki`. */
  name?: string;
  /**
   * The IndexedDB factory and key range class; default the global ones. Tests pass the ones of
   * `fake-indexeddb`.
   */
  indexedDB?: IDBFactory;
  IDBKeyRange?: typeof IDBKeyRange;
  /**
   * Durability hint of every `write` and `clear`. Unset (the default and what the app uses)
   * leaves it to the browser engine, which does not flush every batch: a resolved write survives
   * a tab or browser-process crash; after an operating-system crash or power loss the most recent
   * batches may be missing, each as a whole (see the `Storage` contract). `strict` would add the
   * OS-crash guarantee at the cost of a flush per batch. `kv` is a table of the same database
   * (one database, one log), so what a crash loses is a suffix of the resolved calls, `kv`
   * included, as the contract's prefix-closed durability requires. On Edge and Chrome the suite and a
   * browser-process crash check pass (test:browser, docs/client-core.md); an OS crash is not tested.
   */
  durability?: IdbDurability;
}

/**
 * Schema version 1. A new version is a new `db.version(n)` line with its upgrade, never an edit,
 * and raises {@link SCHEMA_VERSION}.
 */
const SCHEMA_V1 = {
  kv: 'key',
  conversations: 'id',
  // `&[...]`: unique. The adapter validates the slot rule itself (to reject with a clear error
  // and to allow a batch that moves a row); the unique index is the backstop that keeps the
  // database consistent whatever happens.
  messages: 'id, &[conversationId+seqKey]',
  outbox: 'clientMsgId, order',
} as const;

/** The newest schema this code declares; Dexie stores it as native version `SCHEMA_VERSION * 10`. */
const SCHEMA_VERSION = 1;

const SEQ_INDEX = '[conversationId+seqKey]';

const INT64_MIN = -(2n ** 63n);
const INT64_MAX = 2n ** 63n - 1n;

/** A batch converted to rows and checked for in-batch conflicts, before any transaction opens. */
interface PreparedBatch {
  deleteConversations: string[];
  conversations: ConversationRow[];
  messages: MessageRow[];
  /** `[conversationId, seqKey]` → the id the batch puts there. */
  slots: Map<string, string>;
  slotKeys: [string, string][];
  deleteOutbox: string[];
  outbox: OutboxRow[];
}

function slotId(conversationId: string, seqKey: string): string {
  return `${conversationId}\u0000${seqKey}`;
}

function prepare(batch: WriteBatch): PreparedBatch {
  const messages = (batch.putMessages ?? []).map(messageToRow);
  const slots = new Map<string, string>();
  const slotKeys: [string, string][] = [];
  for (const row of messages) {
    const slot = slotId(row.conversationId, row.seqKey);
    const holder = slots.get(slot);
    if (holder === undefined) {
      slots.set(slot, row.id);
      slotKeys.push([row.conversationId, row.seqKey]);
    } else if (holder !== row.id) {
      throw new Error('write rejected: two messages share (conversationId, seq)');
    }
  }
  return {
    deleteConversations: [...(batch.deleteConversations ?? [])],
    conversations: (batch.putConversations ?? []).map(conversationToRow),
    messages,
    slots,
    slotKeys,
    deleteOutbox: [...(batch.deleteOutbox ?? [])],
    outbox: (batch.putOutbox ?? []).map(outboxToRow),
  };
}

/**
 * {@link Storage} on IndexedDB, written with Dexie (docs/m2-plan.md T11).
 *
 * - One `write` is one `readwrite` transaction over `conversations`, `messages` and `outbox`.
 *   Every request of the batch runs inside it, and nothing but IndexedDB requests is awaited in
 *   it, so the transaction cannot auto-commit half way. Any failure (a slot conflict found by the
 *   adapter, a request error, a quota error) aborts it: the database is unchanged and the promise
 *   rejects.
 * - Writes take effect in call order: IndexedDB runs `readwrite` transactions with overlapping
 *   scopes in the order they were created, and `write` creates its transaction synchronously once
 *   the database is open. A read sees every write that resolved before it was issued, since a
 *   write resolves on the transaction's `complete` event.
 * - Rows are converted field by field in both directions (see `encoding.ts`), so values are
 *   copied in and out, `bigint` survives exactly and absent optionals stay absent.
 * - Messages are read through the unique `[conversationId+seqKey]` index, so a window query is a
 *   bounded cursor over one conversation, never a scan.
 */
/** The package that brings this adapter to storage contract v2 (docs/m3-plan.md §4). */
const V2_OWNER = 'm3-client-model';

export class IdbStorage implements Storage {
  private readonly db: Dexie;
  private readonly kvTable: Table<KvRow, string>;
  private readonly conversations: Table<ConversationRow, string>;
  private readonly messages: Table<MessageRow, string>;
  private readonly outbox: Table<OutboxRow, string>;

  constructor(options: IdbStorageOptions = {}) {
    this.db = new Dexie(options.name ?? 'yanki', {
      addons: [],
      autoOpen: false,
      // The adapter never uses liveQuery; the optimistic cache would only cost memory.
      cache: 'disabled',
      ...(options.indexedDB !== undefined ? { indexedDB: options.indexedDB } : {}),
      ...(options.IDBKeyRange !== undefined ? { IDBKeyRange: options.IDBKeyRange } : {}),
      ...(options.durability !== undefined
        ? { chromeTransactionDurability: options.durability }
        : {}),
    });
    this.db.version(SCHEMA_VERSION).stores(SCHEMA_V1);
    this.kvTable = this.db.table('kv');
    this.conversations = this.db.table('conversations');
    this.messages = this.db.table('messages');
    this.outbox = this.db.table('outbox');
  }

  readonly kv: KvStore = {
    get: async (key) => (await this.kvTable.get(key))?.value,
    set: async (key, value) => {
      await this.kvTable.put({ key, value });
    },
    delete: (key) => this.kvTable.delete(key),
    keys: (prefix) =>
      prefix === undefined || prefix === ''
        ? this.kvTable.toCollection().primaryKeys()
        : this.kvTable.where(':id').startsWith(prefix).primaryKeys(),
  };

  async open(): Promise<void> {
    if (this.db.isOpen()) return;
    await this.db.open();
    // Dexie 4 opens a database that a newer schema already upgraded at the installed version,
    // without an error. This code would then read new-shape rows with the v1 converters and
    // write v1-shape rows into the new schema, so it refuses instead (a rolled-back client).
    if (this.db.backendDB().version > SCHEMA_VERSION * 10) {
      this.db.close();
      throw new Error('storage open rejected: the local schema is newer than this client');
    }
  }

  close(): Promise<void> {
    this.db.close();
    return Promise.resolve();
  }

  /** One transaction over the same scope as `write`, so it is ordered with the writes. */
  clear(): Promise<void> {
    return this.db.transaction('rw', [this.conversations, this.messages, this.outbox], async () => {
      await Promise.all([this.conversations.clear(), this.messages.clear(), this.outbox.clear()]);
    });
  }

  /** Storage contract v2 (m3-contracts-seams stub; `m3-client-model` fills it). */
  destroy(): Promise<void> {
    return Promise.reject(new YankiNotImplementedError('IdbStorage.destroy', V2_OWNER));
  }

  write(batch: WriteBatch): Promise<void> {
    let prepared: PreparedBatch;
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
        throw new YankiNotImplementedError('IdbStorage.write (v2 records)', V2_OWNER);
      }
      prepared = prepare(batch);
    } catch (error) {
      return Promise.reject(error instanceof Error ? error : new Error(String(error)));
    }
    return this.db.transaction('rw', [this.conversations, this.messages, this.outbox], () =>
      this.apply(prepared),
    );
  }

  /** Runs inside the batch transaction; awaits IndexedDB requests only. */
  private async apply(batch: PreparedBatch): Promise<void> {
    if (batch.deleteConversations.length > 0) {
      await Promise.all([
        this.conversations.bulkDelete(batch.deleteConversations),
        ...batch.deleteConversations.map((id) =>
          this.messages
            .where(SEQ_INDEX)
            .between([id, MIN_SEQ_KEY], [id, MAX_SEQ_KEY], true, true)
            .delete(),
        ),
      ]);
    }
    if (batch.conversations.length > 0) await this.conversations.bulkPut(batch.conversations);
    if (batch.messages.length > 0) await this.putMessages(batch);
    if (batch.deleteOutbox.length > 0) await this.outbox.bulkDelete(batch.deleteOutbox);
    if (batch.outbox.length > 0) await this.outbox.bulkPut(batch.outbox);
  }

  /**
   * The slot rule of the contract, against the stored rows (after this batch's conversation
   * deletes): a slot the batch targets may be held by the same message, or by a message this batch
   * puts as well (it moves away); any other holder rejects the batch. A holder that moves away is
   * deleted first, so the unique index never sees two rows in one slot.
   */
  private async putMessages(batch: PreparedBatch): Promise<void> {
    const putIds = new Set(batch.messages.map((row) => row.id));
    const moving: string[] = [];
    const strangers: string[] = [];
    await this.messages
      .where(SEQ_INDEX)
      .anyOf(batch.slotKeys)
      .eachKey((key, cursor) => {
        const [conversationId, seqKey] = key as [string, string];
        const holder = cursor.primaryKey;
        if (holder === batch.slots.get(slotId(conversationId, seqKey))) return;
        if (putIds.has(holder)) moving.push(holder);
        else strangers.push(holder);
      });
    if (strangers.length > 0) {
      throw new Error('write rejected: (conversationId, seq) already holds another message');
    }
    if (moving.length > 0) await this.messages.bulkDelete(moving);
    await this.messages.bulkPut(batch.messages);
  }

  async getConversation(id: string): Promise<StoredConversation | undefined> {
    const row = await this.conversations.get(id);
    return row === undefined ? undefined : rowToConversation(row);
  }

  async listConversations(): Promise<StoredConversation[]> {
    return (await this.conversations.toArray()).map(rowToConversation);
  }

  async getMessages(ids: readonly string[]): Promise<(StoredMessage | undefined)[]> {
    if (ids.length === 0) return [];
    const rows = await this.messages.bulkGet([...ids]);
    return rows.map((row) => (row === undefined ? undefined : rowToMessage(row)));
  }

  async listMessages(conversationId: string, query: MessageQuery): Promise<StoredMessage[]> {
    if (query.roots !== undefined) {
      throw new YankiNotImplementedError('IdbStorage.listMessages (roots)', V2_OWNER);
    }
    const { afterSeq, beforeSeq } = query;
    if (afterSeq !== undefined && beforeSeq !== undefined) {
      throw new RangeError('listMessages: afterSeq and beforeSeq are exclusive');
    }
    const limit = Math.max(0, Math.floor(query.limit));
    if (limit === 0) return [];
    const index = this.messages.where(SEQ_INDEX);
    if (afterSeq !== undefined) {
      if (afterSeq >= INT64_MAX) return [];
      const lowerOpen = afterSeq >= INT64_MIN;
      const rows = await index
        .between(
          [conversationId, lowerOpen ? seqKeyBound(afterSeq) : MIN_SEQ_KEY],
          [conversationId, MAX_SEQ_KEY],
          !lowerOpen,
          true,
        )
        .limit(limit)
        .toArray();
      return rows.map(rowToMessage);
    }
    let upperKey = MAX_SEQ_KEY;
    let upperOpen = false;
    if (beforeSeq !== undefined) {
      if (beforeSeq <= INT64_MIN) return [];
      if (beforeSeq <= INT64_MAX) {
        upperKey = seqKeyBound(beforeSeq);
        upperOpen = true;
      }
    }
    const rows = await index
      .between([conversationId, MIN_SEQ_KEY], [conversationId, upperKey], true, !upperOpen)
      .reverse()
      .limit(limit)
      .toArray();
    rows.reverse();
    return rows.map(rowToMessage);
  }

  async listOutbox(): Promise<OutboxEntry[]> {
    return (await this.outbox.orderBy('order').toArray()).map(rowToOutbox);
  }

  /** Storage contract v2 (m3-contracts-seams stub; `m3-client-model` fills it). */
  listThread(
    _conversationId: string,
    _rootId: string,
    _query: MessageQuery,
  ): Promise<StoredMessage[]> {
    return Promise.reject(new YankiNotImplementedError('IdbStorage.listThread', V2_OWNER));
  }

  /** Storage contract v2 (m3-contracts-seams stub; `m3-client-model` fills it). */
  getMessageLocals(_ids: readonly string[]): Promise<(StoredMessageLocal | undefined)[]> {
    return Promise.reject(new YankiNotImplementedError('IdbStorage.getMessageLocals', V2_OWNER));
  }

  /** Storage contract v2 (m3-contracts-seams stub; `m3-client-model` fills it). */
  listOperations(): Promise<StoredOperation[]> {
    return Promise.reject(new YankiNotImplementedError('IdbStorage.listOperations', V2_OWNER));
  }

  /** Storage contract v2 (m3-contracts-seams stub; `m3-client-model` fills it). */
  listActivity(_query: ActivityQuery): Promise<StoredActivity[]> {
    return Promise.reject(new YankiNotImplementedError('IdbStorage.listActivity', V2_OWNER));
  }
}
