import { Dexie } from 'dexie';
import type { StorageV1Content } from '@yanki/core/storage-conformance';
import { conversationToRow, messageToRow, outboxToRow } from '../src/encoding.js';

/**
 * The M2 adapter's database: schema version 1 exactly as M2 declared it, with Dexie's default
 * handlers (the M2 adapter declared none). Used to stand for a v1 store and for an old tab.
 */
export function v1Database(
  name: string,
  deps: { indexedDB?: IDBFactory; IDBKeyRange?: typeof IDBKeyRange } = {},
): Dexie {
  const db = new Dexie(name, { ...deps, autoOpen: false, cache: 'disabled' });
  db.version(1).stores({
    kv: 'key',
    conversations: 'id',
    messages: 'id, &[conversationId+seqKey]',
    outbox: 'clientMsgId, order',
  });
  return db;
}

/** Writes `content` the way the v1 adapter stored it (v1 rows carry no v2 field). */
export async function writeV1(db: Dexie, content: StorageV1Content): Promise<void> {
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

/** The M3 adapter's database: schema versions 1 and 2 exactly as M3 declared them. */
export function v2Database(
  name: string,
  deps: { indexedDB?: IDBFactory; IDBKeyRange?: typeof IDBKeyRange } = {},
): Dexie {
  const db = v1Database(name, deps);
  db.version(2).stores({
    kv: 'key',
    conversations: 'id',
    messages: 'id, &[conversationId+seqKey], [conversationId+threadKey+seqKey]',
    outbox: 'clientMsgId, order',
    messageLocals: 'id, conversationId',
    operations: 'opId, order',
    activity: 'messageId, order, conversationId',
  });
  return db;
}
