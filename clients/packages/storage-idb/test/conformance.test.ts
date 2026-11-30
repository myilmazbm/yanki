import { describe, expect, it } from 'vitest';
import { Dexie } from 'dexie';
import { IDBFactory, IDBKeyRange } from 'fake-indexeddb';
import type { Storage } from '@yanki/core';
import {
  conformanceConversation,
  conformanceMessage,
  conformanceOutboxEntry,
  runStorageConformance,
} from '@yanki/core/storage-conformance';
import type { StorageV1Content } from '@yanki/core/storage-conformance';
import { conversationToRow, messageToRow, outboxToRow } from '../src/encoding.js';
import { IdbStorage } from '../src/index.js';

/** Each store gets its own fake IndexedDB; `reopen` opens the same database again. */
const factories = new WeakMap<Storage, IDBFactory>();

const NAME = 'yanki-test';

function storageOn(indexedDB: IDBFactory): IdbStorage {
  const storage = new IdbStorage({ name: NAME, indexedDB, IDBKeyRange });
  factories.set(storage, indexedDB);
  return storage;
}

/** The M2 adapter's database: schema version 1 exactly as M2 declared it, default handlers. */
function v1Database(indexedDB: IDBFactory): Dexie {
  const db = new Dexie(NAME, { indexedDB, IDBKeyRange, autoOpen: false, cache: 'disabled' });
  db.version(1).stores({
    kv: 'key',
    conversations: 'id',
    messages: 'id, &[conversationId+seqKey]',
    outbox: 'clientMsgId, order',
  });
  return db;
}

/** Writes `content` the way the v1 adapter stored it (v1 rows have no v2 field). */
async function writeV1(indexedDB: IDBFactory, content: StorageV1Content): Promise<void> {
  const db = v1Database(indexedDB);
  await db.open();
  await db.table('conversations').bulkPut(content.conversations.map(conversationToRow));
  await db.table('messages').bulkPut(
    content.messages.map((m) => {
      const { threadKey: _derived, ...v1Row } = messageToRow(m);
      return v1Row;
    }),
  );
  await db.table('outbox').bulkPut(content.outbox.map(outboxToRow));
  await db.table('kv').bulkPut(Object.entries(content.kv).map(([key, value]) => ({ key, value })));
  db.close();
}

runStorageConformance({ describe, it }, 'IndexedDB (Dexie, fake-indexeddb)', {
  create: () => Promise.resolve(storageOn(new IDBFactory())),
  reopen: (storage) => {
    const indexedDB = factories.get(storage);
    if (indexedDB === undefined) throw new Error('unknown store');
    return Promise.resolve(storageOn(indexedDB));
  },
  createV1: async (content) => {
    const indexedDB = new IDBFactory();
    await writeV1(indexedDB, content);
    return storageOn(indexedDB);
  },
});

const V1_CONTENT: StorageV1Content = {
  conversations: [conformanceConversation('c1', { lastSeq: 5n, seqWatermark: 5n })],
  messages: [conformanceMessage('m1', 'c1', 1n)],
  outbox: [conformanceOutboxEntry('o1', 1)],
  kv: { session: 'token' },
};

describe('IdbStorage transaction traps', () => {
  // The adapter's own validation is covered by the suite. This one fails inside IndexedDB, at the
  // last operation of the batch: Dexie's bulk operations swallow the request error event, so only
  // the rejected promise propagating out of the transaction scope aborts the earlier operations.
  it('rolls back the whole batch when a request fails late in it', async () => {
    const storage = storageOn(new IDBFactory());
    await storage.open();
    await storage.write({
      putConversations: [conformanceConversation('c1', { seqWatermark: 1n })],
    });
    const invalidKey = { messageId: undefined, order: 1 };
    await expect(
      storage.write({
        putConversations: [conformanceConversation('c1', { seqWatermark: 2n })],
        putMessages: [conformanceMessage('m1', 'c1', 1n)],
        putMessageLocals: [{ id: 'm1', conversationId: 'c1', seenRev: 1n }],
        putOutbox: [conformanceOutboxEntry('o1', 1)],
        putActivity: [invalidKey as never],
      }),
    ).rejects.toThrow();
    expect((await storage.getConversation('c1'))?.seqWatermark).toBe(1n);
    expect(await storage.getMessages(['m1'])).toEqual([undefined]);
    expect(await storage.getMessageLocals(['m1'])).toEqual([undefined]);
    expect(await storage.listOutbox()).toEqual([]);
    await storage.close();
  });

  // Dexie 4 would silently open the newer database; only the adapter's own check refuses it.
  it('refuses a database that a newer schema version already upgraded', async () => {
    const indexedDB = new IDBFactory();
    const newer = new Dexie(NAME, { indexedDB, IDBKeyRange });
    newer.version(3).stores({ kv: 'key', conversations: 'id', messages: 'id', outbox: 'id' });
    await newer.open();
    newer.close();
    const storage = storageOn(indexedDB);
    await expect(storage.open()).rejects.toThrow(/newer than this client/);
    await expect(storage.listConversations()).rejects.toThrow();
    // Refused before Dexie could "patch" the newer database with this schema's tables.
    expect(await indexedDB.databases()).toEqual([{ name: NAME, version: 30 }]);
  });
});

describe('IdbStorage upgrade and other tabs', () => {
  it('upgrades while a tab of the old version holds the database open', async () => {
    const indexedDB = new IDBFactory();
    await writeV1(indexedDB, V1_CONTENT);
    // The old tab: the M2 adapter's database, open, with a write in flight.
    const oldTab = v1Database(indexedDB);
    await oldTab.open();
    const inFlight = oldTab.table('kv').put({ key: 'old-tab', value: 'wrote' });

    const storage = storageOn(indexedDB);
    await storage.open(); // resolves: the old tab closed itself on the upgrade request
    await inFlight; // its running transaction finished before the close
    expect(oldTab.isOpen()).toBe(false);
    // What the old tab sees from now on: its calls reject, nothing of them is applied.
    await expect(oldTab.table('kv').put({ key: 'old-tab-2', value: 'x' })).rejects.toThrow();
    // And if it opens again: the database is newer than its schema. (The v1 adapter refused that
    // with the same check as `refuses a database that a newer schema version already upgraded`.)
    await oldTab.open();
    expect(oldTab.backendDB().version).toBe(20);
    oldTab.close();

    expect(await storage.kv.get('old-tab')).toBe('wrote');
    expect(await storage.kv.get('old-tab-2')).toBeUndefined();
    expect(await storage.getMessages(['m1'])).toEqual([undefined]);
    expect((await storage.listOutbox())[0]?.transmitted).toBe(true);
    await storage.close();
  });

  it('an interrupted upgrade leaves the v1 database as it was and runs again', async () => {
    const indexedDB = new IDBFactory();
    await writeV1(indexedDB, V1_CONTENT);
    // Abort the upgrade transaction the moment it reaches the outbox: the messages are cleared
    // and the conversations rewritten by then, inside the same versionchange transaction.
    const interrupting = new Proxy(indexedDB, {
      get(target, property, receiver) {
        if (property !== 'open') return Reflect.get(target, property, receiver) as unknown;
        return (name: string, version?: number): IDBOpenDBRequest => {
          const request = target.open(name, version);
          request.addEventListener('upgradeneeded', () => {
            const tx = request.transaction;
            if (tx === null) return;
            const objectStore = tx.objectStore.bind(tx);
            tx.objectStore = (store: string): IDBObjectStore => {
              if (store === 'outbox') tx.abort();
              return objectStore(store);
            };
          });
          return request;
        };
      },
    });
    const interrupted = new IdbStorage({ name: NAME, indexedDB: interrupting, IDBKeyRange });
    await expect(interrupted.open()).rejects.toThrow();

    const check = v1Database(indexedDB);
    await check.open();
    expect(check.backendDB().version).toBe(10);
    expect(await check.table('messages').count()).toBe(1);
    expect(
      ((await check.table('conversations').get('c1')) as { seqWatermark: string }).seqWatermark,
    ).toBe('5');
    expect(await check.table('outbox').get('o1')).not.toHaveProperty('transmitted');
    check.close();

    const storage = storageOn(indexedDB);
    await storage.open();
    expect(await storage.getMessages(['m1'])).toEqual([undefined]);
    expect((await storage.listOutbox())[0]?.transmitted).toBe(true);
    expect(await storage.kv.get('session')).toBe('token');
    await storage.close();
  });

  it('destroy deletes the database itself, also with another tab open on it', async () => {
    const indexedDB = new IDBFactory();
    const storage = storageOn(indexedDB);
    await storage.open();
    await storage.kv.set('session', 'token');
    const otherTab = storageOn(indexedDB);
    await otherTab.open();
    await storage.destroy();
    expect((await indexedDB.databases()).map((d) => d.name)).not.toContain(NAME);
    await expect(otherTab.listConversations()).rejects.toThrow();
  });
});
