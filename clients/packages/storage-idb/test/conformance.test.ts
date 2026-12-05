import { describe, expect, it } from 'vitest';
import { Dexie } from 'dexie';
import { IDBFactory, IDBKeyRange } from 'fake-indexeddb';
import { StorageNewerError } from '@yanki/core';
import type { Storage } from '@yanki/core';
import {
  conformanceConversation,
  conformanceMessage,
  conformanceOutboxEntry,
  runStorageConformance,
} from '@yanki/core/storage-conformance';
import type { StorageV1Content } from '@yanki/core/storage-conformance';
import { IdbStorage } from '../src/index.js';
import { v1Database, v2Database, writeV1 } from './v1-store.js';
import {
  activityToRow,
  conversationToRow,
  messageLocalToRow,
  messageToRow,
  operationToRow,
  outboxToRow,
} from '../src/encoding.js';

/** Each store gets its own fake IndexedDB; `reopen` opens the same database again. */
const factories = new WeakMap<Storage, IDBFactory>();

const NAME = 'yanki-test';

function storageOn(indexedDB: IDBFactory): IdbStorage {
  const storage = new IdbStorage({ name: NAME, indexedDB, IDBKeyRange });
  factories.set(storage, indexedDB);
  return storage;
}

const v1On = (indexedDB: IDBFactory): Dexie => v1Database(NAME, { indexedDB, IDBKeyRange });

async function writeV1On(indexedDB: IDBFactory, content: StorageV1Content): Promise<void> {
  await writeV1(v1On(indexedDB), content);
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
    await writeV1On(indexedDB, content);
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

  // Dexie 4 would silently open the newer database; only the adapter's own check refuses it, with
  // the typed error the client turns into its question (T12) and the queued sends it would lose.
  it('refuses a database that a newer schema version already upgraded', async () => {
    const indexedDB = new IDBFactory();
    const newer = new Dexie(NAME, { indexedDB, IDBKeyRange });
    newer.version(4).stores({ kv: 'key', conversations: 'id', messages: 'id', outbox: 'id' });
    await newer.open();
    await newer.table('outbox').bulkPut([{ id: 'a', shape: 'v4' }, { id: 'b' }]);
    newer.close();
    const storage = storageOn(indexedDB);
    const refusal: unknown = await storage.open().catch((error: unknown) => error);
    expect(refusal).toBeInstanceOf(StorageNewerError);
    expect((refusal as StorageNewerError).pendingSends).toBe(2);
    await expect(storage.listConversations()).rejects.toThrow();
    // Refused before Dexie could "patch" the newer database with this schema's tables.
    expect(await indexedDB.databases()).toEqual([{ name: NAME, version: 40 }]);
    // The client's answer once the user agreed: the database goes, a new one opens empty.
    await storage.destroy();
    await storage.open();
    expect(await storage.listOutbox()).toEqual([]);
    expect(await indexedDB.databases()).toEqual([{ name: NAME, version: 30 }]);
    await storage.close();
  });
});

describe('IdbStorage upgrade and other tabs', () => {
  it('upgrades while a tab of the old version holds the database open', async () => {
    const indexedDB = new IDBFactory();
    await writeV1On(indexedDB, V1_CONTENT);
    // The old tab: the M2 adapter's database, open, with a write in flight.
    const oldTab = v1On(indexedDB);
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
    expect(oldTab.backendDB().version).toBe(30);
    oldTab.close();

    expect(await storage.kv.get('old-tab')).toBe('wrote');
    expect(await storage.kv.get('old-tab-2')).toBeUndefined();
    expect(await storage.getMessages(['m1'])).toEqual([undefined]);
    expect((await storage.listOutbox())[0]?.transmitted).toBe(true);
    await storage.close();
  });

  // docs/protocol.md "Depolama sürümü v3" (T12): held messages are fetched again once; a pending
  // send, the operations, the Activity log and the key/value area survive.
  it('upgrades a v2 store: message state cleared, cursors reset, the queue and the log kept', async () => {
    const indexedDB = new IDBFactory();
    const v2 = v2Database(NAME, { indexedDB, IDBKeyRange });
    await v2.open();
    const conversation = conformanceConversation('c1', {
      lastSeq: 9n,
      lastRev: 4n,
      historyFrontier: 2n,
      seqWatermark: 7n,
      revWatermark: 3n,
      seqApplied: [{ from: 9n, to: 9n }],
      detachedRanges: [{ from: 1n, to: 1n, usedAt: 5 }],
      mentionCount: 2,
    });
    const pending = conformanceOutboxEntry('o1', 1, { transmitted: false });
    await v2.table('conversations').put(conversationToRow(conversation));
    await v2.table('messages').put(messageToRow(conformanceMessage('m1', 'c1', 7n, { rev: 3n })));
    await v2
      .table('messageLocals')
      .put(messageLocalToRow({ id: 'm1', conversationId: 'c1', seenRev: 3n }));
    await v2.table('outbox').put(outboxToRow(pending));
    await v2.table('operations').put(
      operationToRow({
        opId: 'op1',
        kind: 'delete',
        conversationId: 'c1',
        messageId: 'm1',
        createdAt: 1,
        order: 2,
        state: 'pending',
      }),
    );
    await v2.table('activity').put(
      activityToRow({
        messageId: 'm1',
        conversationId: 'c1',
        seq: 7n,
        kind: 'mention',
        senderId: 'u',
        createdAt: 1,
        order: 1,
      }),
    );
    await v2.table('kv').put({ key: 'session', value: 'token' });
    v2.close();

    const storage = storageOn(indexedDB);
    await storage.open();
    const c1 = await storage.getConversation('c1');
    expect(c1).toMatchObject({
      historyFrontier: 9n,
      seqWatermark: 9n,
      revWatermark: 4n,
      seqApplied: [],
    });
    expect(c1?.mentionCount).toBe(2);
    expect(c1).not.toHaveProperty('detachedRanges');
    expect(await storage.getMessages(['m1'])).toEqual([undefined]);
    expect(await storage.getMessageLocals(['m1'])).toEqual([undefined]);
    expect(await storage.listOutbox()).toEqual([pending]);
    expect((await storage.listOperations()).map((op) => op.opId)).toEqual(['op1']);
    expect((await storage.listActivity({ limit: 5 })).map((a) => a.messageId)).toEqual(['m1']);
    expect(await storage.kv.get('session')).toBe('token');
    expect((await indexedDB.databases())[0]?.version).toBe(30);
    await storage.close();
  });

  it('an interrupted upgrade leaves the v1 database as it was and runs again', async () => {
    const indexedDB = new IDBFactory();
    await writeV1On(indexedDB, V1_CONTENT);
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

    const check = v1On(indexedDB);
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

  it('a tab whose store a newer schema takes over is told so; a delete request is not that', async () => {
    const indexedDB = new IDBFactory();
    let told = 0;
    const oldTab = new IdbStorage({
      name: NAME,
      indexedDB,
      IDBKeyRange,
      onVersionChange: () => {
        told += 1;
      },
    });
    await oldTab.open();
    // The newer version's open (one schema exists, so a raw open at the next native version).
    await new Promise<void>((resolve, reject) => {
      const request = indexedDB.open(NAME, 40);
      request.onsuccess = () => {
        request.result.close();
        resolve();
      };
      request.onerror = () => {
        reject(request.error ?? new Error('open failed'));
      };
    });
    await expect.poll(() => told).toBe(1);
    await expect(oldTab.kv.set('after', 'x')).rejects.toThrow();

    const other = new IdbStorage({
      name: 'yanki-test-delete',
      indexedDB,
      IDBKeyRange,
      onVersionChange: () => {
        told += 1;
      },
    });
    await other.open();
    await new IdbStorage({ name: 'yanki-test-delete', indexedDB, IDBKeyRange }).destroy();
    expect(told).toBe(1);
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

  it('a connection that does not close keeps open and destroy waiting and is reported', async () => {
    const indexedDB = new IDBFactory();
    await writeV1On(indexedDB, V1_CONTENT);
    // A tab whose code does not close on the request (frozen, or its own versionchange handler).
    const holdOpen = async (version?: number): Promise<IDBDatabase> => {
      const request = indexedDB.open(NAME, version);
      const db = await new Promise<IDBDatabase>((resolve, reject) => {
        request.onsuccess = () => {
          resolve(request.result);
        };
        request.onerror = () => {
          reject(request.error ?? new Error('open failed'));
        };
      });
      db.onversionchange = () => undefined;
      return db;
    };
    const blocked: string[] = [];
    const storage = new IdbStorage({
      name: NAME,
      indexedDB,
      IDBKeyRange,
      onBlocked: (operation) => blocked.push(operation),
    });

    let stuck = await holdOpen();
    let settled = false;
    const opening = storage.open().then(() => (settled = true));
    await waitFor(() => blocked.length > 0);
    expect([blocked, settled]).toEqual([['open'], false]);
    stuck.close();
    await opening; // the upgrade runs once the other connection closed
    expect(await storage.getMessages(['m1'])).toEqual([undefined]);

    stuck = await holdOpen(30);
    const destroying = storage.destroy();
    await waitFor(() => blocked.length > 1);
    expect(blocked).toEqual(['open', 'destroy']);
    stuck.close();
    await destroying;
    expect((await indexedDB.databases()).map((d) => d.name)).not.toContain(NAME);
  });
});

/** Polls `condition` on the macrotask queue (IndexedDB events are tasks); fails after 2 s. */
async function waitFor(condition: () => boolean): Promise<void> {
  for (let i = 0; i < 200 && !condition(); i += 1) {
    await new Promise((resolve) => setTimeout(resolve, 10));
  }
  if (!condition()) throw new Error('condition not met');
}
