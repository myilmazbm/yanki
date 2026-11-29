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
import { IdbStorage } from '../src/index.js';

/** Each store gets its own fake IndexedDB; `reopen` opens the same database again. */
const factories = new WeakMap<Storage, IDBFactory>();

function storageOn(indexedDB: IDBFactory): IdbStorage {
  const storage = new IdbStorage({ name: 'yanki-test', indexedDB, IDBKeyRange });
  factories.set(storage, indexedDB);
  return storage;
}

runStorageConformance({ describe, it }, 'IndexedDB (Dexie, fake-indexeddb)', {
  create: () => Promise.resolve(storageOn(new IDBFactory())),
  reopen: (storage) => {
    const indexedDB = factories.get(storage);
    if (indexedDB === undefined) throw new Error('unknown store');
    return Promise.resolve(storageOn(indexedDB));
  },
});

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
    const invalidKey = { ...conformanceOutboxEntry('o1', 1), clientMsgId: undefined };
    await expect(
      storage.write({
        putConversations: [conformanceConversation('c1', { seqWatermark: 2n })],
        putMessages: [conformanceMessage('m1', 'c1', 1n)],
        putOutbox: [invalidKey as never],
      }),
    ).rejects.toThrow();
    expect((await storage.getConversation('c1'))?.seqWatermark).toBe(1n);
    expect(await storage.getMessages(['m1'])).toEqual([undefined]);
    await storage.close();
  });

  // Dexie 4 would silently open the newer database; only the adapter's own check refuses it.
  it('refuses a database that a newer schema version already upgraded', async () => {
    const indexedDB = new IDBFactory();
    const newer = new Dexie('yanki-test', { indexedDB, IDBKeyRange });
    newer.version(2).stores({ kv: 'key', conversations: 'id', messages: 'id', outbox: 'id' });
    await newer.open();
    newer.close();
    const storage = storageOn(indexedDB);
    await expect(storage.open()).rejects.toThrow(/newer than this client/);
    await expect(storage.listConversations()).rejects.toThrow();
  });
});
