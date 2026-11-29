import { describe, expect, it } from 'vitest';
import 'fake-indexeddb/auto';
import Dexie from 'dexie';
import { STORAGE_IDB_PACKAGE } from '../src/index.js';

describe('storage-idb skeleton', () => {
  it('runs Dexie on fake-indexeddb under Node', async () => {
    const db = new Dexie('skeleton-probe');
    db.version(1).stores({ items: 'id' });
    await db.table('items').put({ id: 1 });
    expect(await db.table('items').count()).toBe(1);
    db.close();
    await Dexie.delete('skeleton-probe');
    expect(STORAGE_IDB_PACKAGE).toBe('@yanki/storage-idb');
  });
});
