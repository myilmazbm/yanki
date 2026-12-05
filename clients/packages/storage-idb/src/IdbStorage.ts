import { Dexie, type Table, type Transaction } from 'dexie';
import { ACTIVITY_LOG_LIMIT, StorageNewerError } from '@yanki/core';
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
  STORAGE_SCHEMA_VERSION,
} from '@yanki/core';
import {
  type ActivityRow,
  type ConversationRow,
  type KvRow,
  type MessageLocalRow,
  type MessageRow,
  type OperationRow,
  type OutboxRow,
  MAX_SEQ_KEY,
  MIN_SEQ_KEY,
  ROOT_THREAD_KEY,
  activityToRow,
  conversationToRow,
  messageLocalToRow,
  messageToRow,
  operationToRow,
  outboxToRow,
  rowToActivity,
  rowToConversation,
  rowToMessage,
  rowToMessageLocal,
  rowToOperation,
  rowToOutbox,
  seqKeyBound,
  upgradeConversationRowToV2,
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
  /**
   * Called when `open` (an upgrade) or `destroy` has to wait for another connection to the
   * database that has not closed yet (IndexedDB's `blocked` event). The call keeps waiting and
   * resolves once that connection closes; it is not rejected. A tab running this adapter closes
   * itself on the request (see {@link IdbStorage}), so a lasting block means a tab whose code
   * does not run (frozen, hung) or does not close: the app shows the user to close the other
   * Yankı tabs. A cooperating tab with a transaction still running can cause one short block, so
   * the app shows that hint only while the call is still pending, not on the event alone.
   */
  onBlocked?: (operation: IdbBlockedOperation) => void;
  /**
   * Called once when another connection's upgrade request (a newer schema, normally a newer
   * version of the app in another tab) made this connection close itself (see {@link IdbStorage}).
   * From then on every call of this adapter rejects and a new `open` refuses the newer database:
   * the code running here is out of date and only a reload helps. Not called for a delete request
   * (`destroy` by another connection) nor for this adapter's own `close`.
   */
  onVersionChange?: () => void;
}

/** What waits on another connection when {@link IdbStorageOptions.onBlocked} is called. */
export type IdbBlockedOperation = 'open' | 'destroy';

/**
 * Schema version 1 (M2, storage contract v1). Kept as written: Dexie needs every version line to
 * upgrade an old database. A new version is a new `db.version(n)` line with its upgrade, never an
 * edit.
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

/**
 * Schema version 2 (storage contract v2, M3). What each index serves:
 * - `messages [conversationId+seqKey]` (unique): every `listMessages` window, the span deletes
 *   and the cascade of a conversation delete — a bounded key range of one conversation;
 * - `messages [conversationId+threadKey+seqKey]`: `listMessages({roots: true})` (`threadKey` is
 *   the empty string for a message without `parentId`) and `listThread` (`threadKey` = the root);
 *   a window over the roots or over one thread is a bounded key range too, never a filter over
 *   the conversation;
 * - `messageLocals conversationId`, `activity conversationId`: the cascade of a conversation
 *   delete;
 * - `operations order`, `outbox order`: the queue in order;
 * - `activity order`: the Activity page (`order` descending, below a bound) and the log bound.
 */
const SCHEMA_V2 = {
  kv: 'key',
  conversations: 'id',
  messages: 'id, &[conversationId+seqKey], [conversationId+threadKey+seqKey]',
  outbox: 'clientMsgId, order',
  messageLocals: 'id, conversationId',
  operations: 'opId, order',
  activity: 'messageId, order, conversationId',
} as const;

/**
 * Schema version 3 (storage contract v3, M4): the same tables and indexes as v2; message rows and
 * outbox rows gain `attachments`, conversation rows `joinedAt` (no index). Declared as its own
 * version so the upgrade below runs once (docs/protocol.md "Depolama sürümü v3").
 */
const SCHEMA_V3 = SCHEMA_V2;

/**
 * The newest schema this code declares; Dexie stores it as native version `SCHEMA_VERSION * 10`.
 * Typed as the contract's version, so the two cannot drift apart.
 */
const SCHEMA_VERSION: typeof STORAGE_SCHEMA_VERSION = 3;

const SEQ_INDEX = '[conversationId+seqKey]';
const THREAD_INDEX = '[conversationId+threadKey+seqKey]';

const INT64_MIN = -(2n ** 63n);
const INT64_MAX = 2n ** 63n - 1n;

/** A batch converted to rows and checked for in-batch conflicts, before any transaction opens. */
interface PreparedBatch {
  deleteConversations: string[];
  /** `[conversationId, fromKey, toKey]` of each non-empty span. */
  deleteSpans: [string, string, string][];
  conversations: ConversationRow[];
  messages: MessageRow[];
  /** `[conversationId, seqKey]` → the id the batch puts there. */
  slots: Map<string, string>;
  slotKeys: [string, string][];
  deleteMessageLocals: string[];
  messageLocals: MessageLocalRow[];
  deleteOutbox: string[];
  outbox: OutboxRow[];
  deleteOperations: string[];
  operations: OperationRow[];
  deleteActivity: string[];
  activity: ActivityRow[];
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
  const deleteSpans: [string, string, string][] = [];
  for (const span of batch.deleteMessageSpans ?? []) {
    if (span.from > span.to || span.to < INT64_MIN || span.from > INT64_MAX) continue;
    deleteSpans.push([span.conversationId, seqKeyBound(span.from), seqKeyBound(span.to)]);
  }
  return {
    deleteConversations: [...(batch.deleteConversations ?? [])],
    deleteSpans,
    conversations: (batch.putConversations ?? []).map(conversationToRow),
    messages,
    slots,
    slotKeys,
    deleteMessageLocals: [...(batch.deleteMessageLocals ?? [])],
    messageLocals: (batch.putMessageLocals ?? []).map(messageLocalToRow),
    deleteOutbox: [...(batch.deleteOutbox ?? [])],
    outbox: (batch.putOutbox ?? []).map(outboxToRow),
    deleteOperations: [...(batch.deleteOperations ?? [])],
    operations: (batch.putOperations ?? []).map(operationToRow),
    deleteActivity: [...(batch.deleteActivity ?? [])],
    activity: (batch.putActivity ?? []).map(activityToRow),
  };
}

/**
 * The v1 → v2 upgrade (docs/protocol.md "Depolama sürümü v2", T14). It runs inside IndexedDB's
 * `versionchange` transaction, so it is one atomic store operation: if the tab dies or anything
 * fails half way, IndexedDB aborts it, the database stays at version 1 with its v1 data, and the
 * next open runs the upgrade again from the start.
 *
 * Deleted: every stored message (v1 rows lack the M3 fields, so a later change at the same `rev`
 * would never fill them) and with them the hole records (the applied spans of the conversations).
 * Reset: every conversation's `H`, `W`, `Wr` as on a first load ({@link upgradeConversationRowToV2}).
 * Kept: the conversation rows themselves (the last `/sync` rows), the outbox and the key/value
 * area. Every outbox entry is marked `transmitted: true`: a v1 client may have written its frame
 * to a socket before the restart, so an edit or delete of it must become its own operation (rule
 * 3). The v2 tables (message locals, operations, Activity) start empty: v1 had none of them.
 */
async function upgradeV1ToV2(tx: Transaction): Promise<void> {
  await clearMessageState(tx);
  await tx
    .table<OutboxRow, string>('outbox')
    .toCollection()
    .modify((row) => {
      row.transmitted = true;
    });
}

/** The message-state part of an upgrade: messages gone, every conversation's cursors reset. */
async function clearMessageState(tx: Transaction): Promise<void> {
  await tx.table('messages').clear();
  await tx
    .table<ConversationRow, string>('conversations')
    .toCollection()
    .modify((row, ref) => {
      ref.value = upgradeConversationRowToV2(row);
    });
}

/**
 * The v2 → v3 upgrade (docs/protocol.md "Depolama sürümü v3", T12): message state gained
 * `attachments`, so the rule of v2 applies again in IndexedDB's `versionchange` transaction (one
 * atomic store operation; an interrupted upgrade starts over at the next open). Deleted: every
 * stored message, every message-local record (the per-message `rev` facts), the hole records and the
 * detached ranges; reset: every conversation's `H`, `W`, `Wr` as on a first load. Kept: the
 * conversation rows, the outbox (a v2 entry keeps its `transmitted` mark; it has no attachments),
 * the operations, the Activity items and the key/value area.
 */
async function upgradeV2ToV3(tx: Transaction): Promise<void> {
  await clearMessageState(tx);
  await tx.table('messageLocals').clear();
}

/**
 * The queued sends of a database written by a newer schema, counted without reading their shape:
 * opened with the raw factory at its current version (no upgrade request), `undefined` when the
 * table is not there or anything fails. Only for {@link StorageNewerError.pendingSends}.
 */
function countNewerOutbox(factory: IDBFactory, name: string): Promise<number | undefined> {
  return new Promise((resolve) => {
    let request: IDBOpenDBRequest;
    try {
      request = factory.open(name);
    } catch {
      resolve(undefined);
      return;
    }
    request.onerror = () => {
      resolve(undefined);
    };
    request.onblocked = () => {
      resolve(undefined);
    };
    request.onsuccess = () => {
      const db = request.result;
      const done = (value: number | undefined): void => {
        db.close();
        resolve(value);
      };
      try {
        if (!db.objectStoreNames.contains('outbox')) {
          done(undefined);
          return;
        }
        const count = db.transaction('outbox', 'readonly').objectStore('outbox').count();
        count.onsuccess = () => {
          done(count.result);
        };
        count.onerror = () => {
          done(undefined);
        };
      } catch {
        done(undefined);
      }
    };
  });
}

/**
 * {@link Storage} on IndexedDB, written with Dexie (docs/m2-plan.md T11, docs/m3-plan.md T14).
 *
 * - One `write` is one `readwrite` transaction over every table but `kv`. Every request of the
 *   batch runs inside it, in the contract's order, and nothing but IndexedDB requests is awaited
 *   in it, so the transaction cannot auto-commit half way. Any failure (a slot conflict found by
 *   the adapter, a request error, a quota error) aborts it: the database is unchanged and the
 *   promise rejects.
 * - Writes take effect in call order: IndexedDB runs `readwrite` transactions with overlapping
 *   scopes in the order they were created, and `write` creates its transaction synchronously once
 *   the database is open. A read sees every write that resolved before it was issued, since a
 *   write resolves on the transaction's `complete` event.
 * - Rows are converted field by field in both directions (see `encoding.ts`), so values are
 *   copied in and out, `bigint` survives exactly and absent optionals stay absent.
 * - Every read is a key lookup or a bounded key range of one index (see the schema).
 *
 * Several tabs. The upgrade needs every other connection to the database closed. Each connection
 * this adapter opens (the v1 adapter of M2 included, which declared no handler of its own) answers
 * another tab's upgrade or delete request with Dexie's default `versionchange` handler: it closes
 * the database once its running transactions finish. So a tab still open on the old version does
 * not block the new tab: the new tab's `open()` waits only for that close, upgrades and resolves.
 * The old tab sees its next `write` or read reject (the database is closed; nothing of it was
 * applied) and, if its code calls `open()` again, a refusal: its schema is older than the one on
 * disk (the v1 adapter refuses a newer database, as this one does). A reload loads the new code.
 * `destroy` uses the same path (a delete request), so open tabs do not block it either. A
 * connection that does not close (a frozen tab, or code with its own `versionchange` handler)
 * keeps `open()` and `destroy()` waiting until it does; `onBlocked` tells the app so it can ask
 * the user to close the other tabs. `onVersionChange` tells the old tab's app that its store was
 * closed by an upgrade, so it can stop and offer a reload instead of failing call by call.
 */
export class IdbStorage implements Storage {
  private readonly db: Dexie;
  private readonly name: string;
  private readonly factory: IDBFactory | undefined;
  private readonly kvTable: Table<KvRow, string>;
  private readonly conversations: Table<ConversationRow, string>;
  private readonly messages: Table<MessageRow, string>;
  private readonly outbox: Table<OutboxRow, string>;
  private readonly messageLocals: Table<MessageLocalRow, string>;
  private readonly operations: Table<OperationRow, string>;
  private readonly activity: Table<ActivityRow, string>;
  /** The call that issued the open or delete request IndexedDB may report as blocked. */
  private pending: IdbBlockedOperation = 'open';

  constructor(options: IdbStorageOptions = {}) {
    this.name = options.name ?? 'yanki';
    this.factory = options.indexedDB ?? (typeof indexedDB === 'undefined' ? undefined : indexedDB);
    this.db = new Dexie(this.name, {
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
    this.db.version(1).stores(SCHEMA_V1);
    this.db.version(2).stores(SCHEMA_V2).upgrade(upgradeV1ToV2);
    this.db.version(3).stores(SCHEMA_V3).upgrade(upgradeV2ToV3);
    const onBlocked = options.onBlocked;
    if (onBlocked !== undefined) {
      this.db.on('blocked', () => {
        onBlocked(this.pending);
      });
    }
    const onVersionChange = options.onVersionChange;
    if (onVersionChange !== undefined) {
      // Runs after Dexie's own handler, which closes the connection; `newVersion` is null for a
      // delete request.
      this.db.on('versionchange', (event: IDBVersionChangeEvent) => {
        if (event.newVersion !== null && event.newVersion > 0) onVersionChange();
      });
    }
    this.kvTable = this.db.table('kv');
    this.conversations = this.db.table('conversations');
    this.messages = this.db.table('messages');
    this.outbox = this.db.table('outbox');
    this.messageLocals = this.db.table('messageLocals');
    this.operations = this.db.table('operations');
    this.activity = this.db.table('activity');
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

  /** Every table a batch or `clear` touches, in one transaction scope. */
  private get rowTables(): Table[] {
    return [
      this.conversations,
      this.messages,
      this.outbox,
      this.messageLocals,
      this.operations,
      this.activity,
    ];
  }

  /**
   * Refuses a database that a newer schema already upgraded (a rolled-back client): this code
   * would read new-shape rows with the v3 converters and write v3-shape rows into the new schema.
   * Dexie 4 opens such a database at its installed version without an error, and before that
   * "patches" it (adds the tables and indexes this schema declares that it lacks), so the version
   * is read first through `indexedDB.databases()` where the engine has it (every engine this
   * adapter targets has); the check after the open stays as the backstop. The refusal is a
   * {@link StorageNewerError} with the number of queued sends the newer database holds (counted
   * without reading their rows); {@link destroy} removes the database (T12: the client asks the
   * user first).
   */
  async open(): Promise<void> {
    if (this.db.isOpen()) return;
    const refuse = async (): Promise<StorageNewerError> =>
      new StorageNewerError(
        this.factory === undefined ? undefined : await countNewerOutbox(this.factory, this.name),
      );
    if (typeof this.factory?.databases === 'function') {
      const installed = (await this.factory.databases()).find((d) => d.name === this.name);
      if ((installed?.version ?? 0) > SCHEMA_VERSION * 10) throw await refuse();
    }
    this.pending = 'open';
    await this.db.open();
    if (this.db.backendDB().version > SCHEMA_VERSION * 10) {
      this.db.close();
      throw await refuse();
    }
  }

  close(): Promise<void> {
    this.db.close();
    return Promise.resolve();
  }

  /** One transaction over the same scope as `write`, so it is ordered with the writes. */
  clear(): Promise<void> {
    return this.db.transaction('rw', this.rowTables, async () => {
      await Promise.all(this.rowTables.map((table) => table.clear()));
    });
  }

  /**
   * Closes this connection and deletes the database (`indexedDB.deleteDatabase`), `kv` included.
   * Other open connections close themselves on the delete request (see the class comment);
   * IndexedDB resolves the delete once they did; one that does not close keeps it waiting (see
   * {@link IdbStorageOptions.onBlocked}). A later {@link open} creates an empty database.
   */
  async destroy(): Promise<void> {
    this.pending = 'destroy';
    await this.db.delete({ disableAutoOpen: true });
  }

  write(batch: WriteBatch): Promise<void> {
    let prepared: PreparedBatch;
    try {
      prepared = prepare(batch);
    } catch (error) {
      return Promise.reject(error instanceof Error ? error : new Error(String(error)));
    }
    return this.db.transaction('rw', this.rowTables, () => this.apply(prepared));
  }

  /** Runs inside the batch transaction; awaits IndexedDB requests only, in the contract's order. */
  private async apply(batch: PreparedBatch): Promise<void> {
    if (batch.deleteConversations.length > 0) {
      const ids = batch.deleteConversations;
      await Promise.all([
        this.conversations.bulkDelete(ids),
        ...ids.map((id) =>
          this.messages
            .where(SEQ_INDEX)
            .between([id, MIN_SEQ_KEY], [id, MAX_SEQ_KEY], true, true)
            .delete(),
        ),
        this.messageLocals.where('conversationId').anyOf(ids).delete(),
        this.activity.where('conversationId').anyOf(ids).delete(),
      ]);
    }
    if (batch.deleteSpans.length > 0) {
      await Promise.all(
        batch.deleteSpans.map(([id, from, to]) =>
          this.messages.where(SEQ_INDEX).between([id, from], [id, to], true, true).delete(),
        ),
      );
    }
    if (batch.conversations.length > 0) await this.conversations.bulkPut(batch.conversations);
    if (batch.messages.length > 0) await this.putMessages(batch);
    if (batch.deleteMessageLocals.length > 0) {
      await this.messageLocals.bulkDelete(batch.deleteMessageLocals);
    }
    if (batch.messageLocals.length > 0) await this.messageLocals.bulkPut(batch.messageLocals);
    if (batch.deleteOutbox.length > 0) await this.outbox.bulkDelete(batch.deleteOutbox);
    if (batch.outbox.length > 0) await this.outbox.bulkPut(batch.outbox);
    if (batch.deleteOperations.length > 0) await this.operations.bulkDelete(batch.deleteOperations);
    if (batch.operations.length > 0) await this.operations.bulkPut(batch.operations);
    if (batch.deleteActivity.length > 0) await this.activity.bulkDelete(batch.deleteActivity);
    if (batch.activity.length > 0) {
      await this.activity.bulkPut(batch.activity);
      // The bound: only puts can exceed it. The table holds at most LIMIT + one batch of rows.
      const excess = (await this.activity.count()) - ACTIVITY_LOG_LIMIT;
      if (excess > 0) {
        await this.activity.bulkDelete(
          await this.activity.orderBy('order').limit(excess).primaryKeys(),
        );
      }
    }
  }

  /**
   * The slot rule of the contract, against the stored rows (after this batch's conversation and
   * span deletes): a slot the batch targets may be held by the same message, or by a message this
   * batch puts as well (it moves away); any other holder rejects the batch. A holder that moves
   * away is deleted first, so the unique index never sees two rows in one slot.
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

  listMessages(conversationId: string, query: MessageQuery): Promise<StoredMessage[]> {
    return query.roots === true
      ? this.window(THREAD_INDEX, [conversationId, ROOT_THREAD_KEY], query)
      : this.window(SEQ_INDEX, [conversationId], query);
  }

  listThread(
    conversationId: string,
    rootId: string,
    query: MessageQuery,
  ): Promise<StoredMessage[]> {
    return this.window(THREAD_INDEX, [conversationId, rootId], query);
  }

  /**
   * A {@link MessageQuery} window as one bounded cursor over `index`, whose key is `prefix`
   * followed by the `seqKey`: at most `limit` rows are read, whatever the store holds.
   */
  private async window(
    index: string,
    prefix: readonly string[],
    query: MessageQuery,
  ): Promise<StoredMessage[]> {
    const { afterSeq, beforeSeq } = query;
    if (afterSeq !== undefined && beforeSeq !== undefined) {
      throw new RangeError('listMessages: afterSeq and beforeSeq are exclusive');
    }
    const limit = Math.max(0, Math.floor(query.limit));
    if (limit === 0) return [];
    const where = this.messages.where(index);
    if (afterSeq !== undefined) {
      if (afterSeq >= INT64_MAX) return [];
      const lowerOpen = afterSeq >= INT64_MIN;
      const rows = await where
        .between(
          [...prefix, lowerOpen ? seqKeyBound(afterSeq) : MIN_SEQ_KEY],
          [...prefix, MAX_SEQ_KEY],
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
    const rows = await where
      .between([...prefix, MIN_SEQ_KEY], [...prefix, upperKey], true, !upperOpen)
      .reverse()
      .limit(limit)
      .toArray();
    rows.reverse();
    return rows.map(rowToMessage);
  }

  async listOutbox(): Promise<OutboxEntry[]> {
    return (await this.outbox.orderBy('order').toArray()).map(rowToOutbox);
  }

  async getMessageLocals(ids: readonly string[]): Promise<(StoredMessageLocal | undefined)[]> {
    if (ids.length === 0) return [];
    const rows = await this.messageLocals.bulkGet([...ids]);
    return rows.map((row) => (row === undefined ? undefined : rowToMessageLocal(row)));
  }

  async listOperations(): Promise<StoredOperation[]> {
    return (await this.operations.orderBy('order').toArray()).map(rowToOperation);
  }

  async listActivity(query: ActivityQuery): Promise<StoredActivity[]> {
    const limit = Math.max(0, Math.floor(query.limit));
    if (limit === 0) return [];
    const range =
      query.beforeOrder === undefined
        ? this.activity.orderBy('order')
        : this.activity.where('order').below(query.beforeOrder);
    return (await range.reverse().limit(limit).toArray()).map(rowToActivity);
  }
}
