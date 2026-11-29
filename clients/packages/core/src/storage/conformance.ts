import type {
  OutboxEntry,
  Storage,
  StoredConversation,
  StoredMessage,
  WriteBatch,
} from './Storage.js';

/**
 * Conformance suite of storage contract v1. Every adapter runs it from its own test file:
 *
 * ```ts
 * import { describe, it } from 'vitest';
 * import { runStorageConformance } from '@yanki/core/storage-conformance';
 * runStorageConformance({ describe, it }, 'IndexedDB', { create: () => openFreshIdbStorage() });
 * ```
 *
 * It is framework-agnostic (the test runner's `describe`/`it` are passed in, failures are thrown
 * errors), so `@yanki/core` keeps zero runtime dependencies.
 */

/** The two functions of a test runner the suite needs. */
export interface ConformanceTestApi {
  describe(name: string, body: () => void): void;
  it(name: string, body: () => Promise<void>): void;
}

export interface StorageConformanceOptions {
  /** A fresh, empty store for one test; the suite calls `open()` on it. */
  create(): Promise<Storage>;
  /**
   * The same underlying store seen through a new instance, as after a process restart. When
   * given, the suite checks that committed data survives `close()` and reopening.
   */
  reopen?(storage: Storage): Promise<Storage>;
  /** Release a store after a test (delete the database). */
  dispose?(storage: Storage): Promise<void>;
}

/** Largest `int64`: bigints must round-trip beyond `Number.MAX_SAFE_INTEGER`. */
const INT64_MAX = 9_223_372_036_854_775_807n;

export function conformanceConversation(
  id: string,
  overrides: Partial<StoredConversation> = {},
): StoredConversation {
  return {
    id,
    synced: true,
    type: 'group',
    role: 'member',
    lastSeq: 0n,
    lastRev: 0n,
    lastReadSeq: 0n,
    visibleFromSeq: 1n,
    membersRev: 1n,
    historyFrontier: 0n,
    seqWatermark: 0n,
    revWatermark: 0n,
    seqApplied: [],
    revApplied: [],
    membersStale: false,
    ...overrides,
  };
}

export function conformanceMessage(
  id: string,
  conversationId: string,
  seq: bigint,
  overrides: Partial<StoredMessage> = {},
): StoredMessage {
  return {
    id,
    conversationId,
    seq,
    rev: 0n,
    senderId: 'u-sender',
    clientMsgId: `cm-${id}`,
    body: `body ${id}`,
    metadata: '',
    createdAt: 1_725_540_000_000,
    ...overrides,
  };
}

export function conformanceOutboxEntry(
  clientMsgId: string,
  order: number,
  overrides: Partial<OutboxEntry> = {},
): OutboxEntry {
  return {
    clientMsgId,
    conversationId: 'c1',
    body: `send ${clientMsgId}`,
    metadata: '',
    createdAt: 1_725_540_000_000 + order,
    order,
    state: 'pending',
    ...overrides,
  };
}

class ConformanceFailure extends Error {}

function describeValue(value: unknown): string {
  if (typeof value === 'bigint') return `${value.toString()}n`;
  try {
    return JSON.stringify(value, (_k, v: unknown) =>
      typeof v === 'bigint' ? `${v.toString()}n` : v,
    );
  } catch {
    return String(value);
  }
}

/** Deep equality with exact `bigint` comparison and "absent ≠ undefined" for own keys. */
function difference(expected: unknown, actual: unknown, path: string): string | null {
  if (typeof expected !== typeof actual) {
    return `${path}: expected ${describeValue(expected)}, got ${describeValue(actual)}`;
  }
  if (expected === null || typeof expected !== 'object') {
    return Object.is(expected, actual)
      ? null
      : `${path}: expected ${describeValue(expected)}, got ${describeValue(actual)}`;
  }
  if (actual === null || typeof actual !== 'object') {
    return `${path}: expected an object, got ${describeValue(actual)}`;
  }
  if (Array.isArray(expected) !== Array.isArray(actual)) {
    return `${path}: array/object mismatch`;
  }
  const expectedKeys = Object.keys(expected).sort();
  const actualKeys = Object.keys(actual).sort();
  if (expectedKeys.join('\u0000') !== actualKeys.join('\u0000')) {
    return `${path}: keys ${describeValue(actualKeys)}, expected ${describeValue(expectedKeys)}`;
  }
  for (const key of expectedKeys) {
    const mismatch = difference(
      (expected as Record<string, unknown>)[key],
      (actual as Record<string, unknown>)[key],
      `${path}.${key}`,
    );
    if (mismatch !== null) return mismatch;
  }
  return null;
}

function assertEqual(actual: unknown, expected: unknown, what: string): void {
  const mismatch = difference(expected, actual, what);
  if (mismatch !== null) throw new ConformanceFailure(mismatch);
}

function assert(condition: boolean, message: string): asserts condition {
  if (!condition) throw new ConformanceFailure(message);
}

async function assertRejects(promise: Promise<unknown>, what: string): Promise<void> {
  try {
    await promise;
  } catch {
    return;
  }
  throw new ConformanceFailure(`${what}: expected the write to be rejected`);
}

async function snapshot(storage: Storage, conversationIds: readonly string[]): Promise<unknown> {
  const conversations = (await storage.listConversations()).sort((a, b) =>
    a.id < b.id ? -1 : a.id > b.id ? 1 : 0,
  );
  const messages: StoredMessage[] = [];
  for (const id of conversationIds) {
    messages.push(...(await storage.listMessages(id, { limit: 10_000 })));
  }
  return { conversations, messages, outbox: await storage.listOutbox() };
}

/** Register the suite with the given test runner. */
export function runStorageConformance(
  api: ConformanceTestApi,
  adapterName: string,
  options: StorageConformanceOptions,
): void {
  const test = (name: string, body: (storage: Storage) => Promise<void>): void => {
    api.it(name, async () => {
      const storage = await options.create();
      await storage.open();
      try {
        await body(storage);
      } finally {
        await storage.close();
        await options.dispose?.(storage);
      }
    });
  };

  api.describe(`storage contract v1: ${adapterName}`, () => {
    test('starts empty', async (storage) => {
      assertEqual(await storage.listConversations(), [], 'conversations');
      assertEqual(await storage.listOutbox(), [], 'outbox');
      assertEqual(await storage.listMessages('c1', { limit: 10 }), [], 'messages');
      assertEqual(await storage.getMessages(['m1']), [undefined], 'getMessages');
      assertEqual(await storage.getConversation('c1'), undefined, 'getConversation');
    });

    test('round-trips every field exactly, int64 range and absent optionals included', async (storage) => {
      const full = conformanceConversation('c1', {
        type: 'dm',
        role: 'owner',
        title: 'Başlık',
        dmPeerId: 'u-peer',
        lastSeq: INT64_MAX,
        lastRev: INT64_MAX - 1n,
        lastReadSeq: 9_007_199_254_740_993n,
        visibleFromSeq: 6n,
        membersRev: 4n,
        lastMessageAt: 1_725_540_000_123,
        historyFrontier: 5n,
        seqWatermark: 9_007_199_254_740_993n,
        revWatermark: 3n,
        seqApplied: [
          { from: 9_007_199_254_740_995n, to: 9_007_199_254_740_999n },
          { from: INT64_MAX, to: INT64_MAX },
        ],
        revApplied: [{ from: 5n, to: 5n }],
        lastReceivedAt: 1_725_540_000_456,
        membersStale: true,
      });
      const stub: StoredConversation = {
        id: 'c2',
        synced: false,
        lastSeq: 0n,
        lastRev: 0n,
        lastReadSeq: 0n,
        visibleFromSeq: 1n,
        membersRev: 0n,
        historyFrontier: 0n,
        seqWatermark: 0n,
        revWatermark: 0n,
        seqApplied: [],
        revApplied: [],
        membersStale: false,
      };
      const deleted = conformanceMessage('m1', 'c1', INT64_MAX, {
        rev: 7n,
        body: '',
        deletedAt: 1_725_540_000_789,
      });
      const plain = conformanceMessage('m2', 'c1', 1n, {
        body: 'Merhaba 👋 çğış',
        metadata: '{"k":1}',
      });
      const failed = conformanceOutboxEntry('o1', 1, {
        state: 'failed',
        error: 'ERROR_CODE_CONFLICT',
      });
      const pending = conformanceOutboxEntry('o2', 2);
      await storage.write({
        putConversations: [full, stub],
        putMessages: [deleted, plain],
        putOutbox: [failed, pending],
      });
      assertEqual(await storage.getConversation('c1'), full, 'conversation c1');
      assertEqual(await storage.getConversation('c2'), stub, 'conversation c2');
      assertEqual(
        await storage.getMessages(['m1', 'm2', 'nope']),
        [deleted, plain, undefined],
        'messages',
      );
      assertEqual(await storage.listOutbox(), [failed, pending], 'outbox');
    });

    test('copies values in and out', async (storage) => {
      const conversation = conformanceConversation('c1', { seqApplied: [{ from: 3n, to: 4n }] });
      const message = conformanceMessage('m1', 'c1', 1n);
      await storage.write({ putConversations: [conversation], putMessages: [message] });
      conversation.title = 'changed after write';
      const firstSpan = conversation.seqApplied[0];
      if (firstSpan !== undefined) firstSpan.to = 99n;
      message.body = 'changed after write';
      const read = await storage.getConversation('c1');
      assert(
        read !== undefined && read.title === undefined,
        'a write argument mutated after the write leaked into the store',
      );
      assertEqual(read.seqApplied, [{ from: 3n, to: 4n }], 'span copied on write');
      read.seqApplied.push({ from: 10n, to: 10n });
      read.membersStale = true;
      assertEqual(
        (await storage.getConversation('c1'))?.seqApplied,
        [{ from: 3n, to: 4n }],
        'span copied on read',
      );
      const [readMessage] = await storage.getMessages(['m1']);
      assert(readMessage?.body === 'body m1', 'message copied on write');
      readMessage.body = 'changed after read';
      const [again] = await storage.getMessages(['m1']);
      assert(again?.body === 'body m1', 'message copied on read');
    });

    test('replaces rows by key', async (storage) => {
      await storage.write({
        putConversations: [conformanceConversation('c1', { seqWatermark: 1n })],
        putMessages: [conformanceMessage('m1', 'c1', 1n)],
        putOutbox: [conformanceOutboxEntry('o1', 1)],
      });
      await storage.write({
        putConversations: [conformanceConversation('c1', { seqWatermark: 2n })],
        putMessages: [conformanceMessage('m1', 'c1', 1n, { rev: 3n, body: '' })],
        putOutbox: [
          conformanceOutboxEntry('o1', 1, { state: 'failed', error: 'ERROR_CODE_NOT_FOUND' }),
        ],
      });
      assertEqual((await storage.getConversation('c1'))?.seqWatermark, 2n, 'conversation replaced');
      assertEqual(
        await storage.listMessages('c1', { limit: 10 }),
        [conformanceMessage('m1', 'c1', 1n, { rev: 3n, body: '' })],
        'message replaced, not duplicated',
      );
      assertEqual(
        await storage.listOutbox(),
        [conformanceOutboxEntry('o1', 1, { state: 'failed', error: 'ERROR_CODE_NOT_FOUND' })],
        'outbox entry replaced',
      );
    });

    test('rejects a whole batch that breaks (conversationId, seq) uniqueness', async (storage) => {
      await storage.write({
        putConversations: [conformanceConversation('c1')],
        putMessages: [conformanceMessage('m1', 'c1', 1n)],
        putOutbox: [conformanceOutboxEntry('o1', 1)],
      });
      const before = await snapshot(storage, ['c1', 'c2']);
      const inBatch: WriteBatch = {
        putConversations: [
          conformanceConversation('c1', { seqWatermark: 9n }),
          conformanceConversation('c2'),
        ],
        putMessages: [conformanceMessage('m2', 'c2', 1n), conformanceMessage('m3', 'c2', 1n)],
        deleteOutbox: ['o1'],
        putOutbox: [conformanceOutboxEntry('o2', 2)],
      };
      await assertRejects(storage.write(inBatch), 'duplicate seq inside one batch');
      assertEqual(await snapshot(storage, ['c1', 'c2']), before, 'state after a rejected batch');
      const againstStored: WriteBatch = {
        putConversations: [conformanceConversation('c1', { seqWatermark: 9n })],
        putMessages: [conformanceMessage('m4', 'c1', 2n), conformanceMessage('m5', 'c1', 1n)],
        deleteOutbox: ['o1'],
      };
      await assertRejects(storage.write(againstStored), 'seq already held by another message');
      assertEqual(await snapshot(storage, ['c1', 'c2']), before, 'state after a rejected batch');
      // The same message written again is not a conflict.
      await storage.write({ putMessages: [conformanceMessage('m1', 'c1', 1n, { rev: 1n })] });
      assertEqual((await storage.getMessages(['m1']))[0]?.rev, 1n, 'same id, same seq');
    });

    test('deleting a conversation removes its messages only, and runs before the puts', async (storage) => {
      await storage.write({
        putConversations: [conformanceConversation('c1'), conformanceConversation('c2')],
        putMessages: [
          conformanceMessage('m1', 'c1', 1n),
          conformanceMessage('m2', 'c1', 2n),
          conformanceMessage('m3', 'c2', 1n),
        ],
        putOutbox: [conformanceOutboxEntry('o1', 1)],
      });
      await storage.write({ deleteConversations: ['c1', 'unknown'] });
      assertEqual(await storage.getConversation('c1'), undefined, 'conversation deleted');
      assertEqual(
        await storage.getMessages(['m1', 'm2', 'm3']),
        [undefined, undefined, conformanceMessage('m3', 'c2', 1n)],
        'cascade',
      );
      assertEqual((await storage.listOutbox()).length, 1, 'outbox untouched');
      // Reset in one batch: delete, then put the same conversation with fresh messages; the old
      // seq slots are free again.
      await storage.write({
        putConversations: [conformanceConversation('c2', { seqWatermark: 1n })],
      });
      await storage.write({
        deleteConversations: ['c2'],
        putConversations: [conformanceConversation('c2', { seqWatermark: 0n })],
        putMessages: [conformanceMessage('m9', 'c2', 1n)],
      });
      assertEqual((await storage.getConversation('c2'))?.seqWatermark, 0n, 'put after delete');
      assertEqual(
        (await storage.listMessages('c2', { limit: 10 })).map((m) => m.id),
        ['m9'],
        'old messages gone, new ones kept',
      );
    });

    test('lists message windows seq ascending', async (storage) => {
      const messages: StoredMessage[] = [];
      for (const seq of [5n, 1n, 3n, 2n, 4n, 9_007_199_254_740_993n]) {
        messages.push(conformanceMessage(`m${seq.toString()}`, 'c1', seq));
      }
      messages.push(conformanceMessage('other', 'c2', 3n));
      await storage.write({ putMessages: messages });
      const seqs = async (query: Parameters<Storage['listMessages']>[1]): Promise<bigint[]> =>
        (await storage.listMessages('c1', query)).map((m) => m.seq);
      assertEqual(await seqs({ limit: 3 }), [4n, 5n, 9_007_199_254_740_993n], 'newest');
      assertEqual(await seqs({ limit: 100 }), [1n, 2n, 3n, 4n, 5n, 9_007_199_254_740_993n], 'all');
      assertEqual(await seqs({ afterSeq: 2n, limit: 2 }), [3n, 4n], 'after');
      assertEqual(await seqs({ beforeSeq: 4n, limit: 2 }), [2n, 3n], 'before');
      assertEqual(await seqs({ beforeSeq: 1n, limit: 5 }), [], 'before the first');
      assertEqual(
        await seqs({ afterSeq: 9_007_199_254_740_992n, limit: 5 }),
        [9_007_199_254_740_993n],
        'beyond 2^53',
      );
    });

    test('keeps the outbox in order and deletes by clientMsgId', async (storage) => {
      await storage.write({
        putOutbox: [
          conformanceOutboxEntry('b', 20),
          conformanceOutboxEntry('a', 10),
          conformanceOutboxEntry('c', 30),
        ],
      });
      assertEqual(
        (await storage.listOutbox()).map((e) => e.clientMsgId),
        ['a', 'b', 'c'],
        'order',
      );
      await storage.write({ deleteOutbox: ['b', 'unknown'] });
      assertEqual(
        (await storage.listOutbox()).map((e) => e.clientMsgId),
        ['a', 'c'],
        'after delete',
      );
    });

    test('applies writes in call order without awaiting in between', async (storage) => {
      const writes = [1n, 2n, 3n, 4n, 5n].map((watermark) =>
        storage.write({
          putConversations: [conformanceConversation('c1', { seqWatermark: watermark })],
        }),
      );
      writes.push(
        storage.write({ deleteOutbox: ['none'], putOutbox: [conformanceOutboxEntry('o1', 1)] }),
      );
      writes.push(storage.write({ deleteOutbox: ['o1'] }));
      await Promise.all(writes);
      assertEqual((await storage.getConversation('c1'))?.seqWatermark, 5n, 'last write wins');
      assertEqual(await storage.listOutbox(), [], 'delete after put');
    });

    test('key/value area', async (storage) => {
      await storage.kv.set('session:token', 'abc');
      await storage.kv.set('session:device', 'dev-1');
      await storage.kv.set('flag', 'on');
      assert((await storage.kv.get('session:token')) === 'abc', 'kv get');
      assert((await storage.kv.get('missing')) === undefined, 'kv missing');
      assertEqual(
        (await storage.kv.keys('session:')).sort(),
        ['session:device', 'session:token'],
        'kv prefix',
      );
      await storage.kv.delete('flag');
      assert((await storage.kv.get('flag')) === undefined, 'kv delete');
    });

    test('clear drops the rows and keeps the key/value area', async (storage) => {
      await storage.kv.set('session', 'v');
      await storage.write({
        putConversations: [conformanceConversation('c1')],
        putMessages: [conformanceMessage('m1', 'c1', 1n)],
        putOutbox: [conformanceOutboxEntry('o1', 1)],
      });
      await storage.clear();
      assertEqual(
        await snapshot(storage, ['c1']),
        { conversations: [], messages: [], outbox: [] },
        'after clear',
      );
      assertEqual(await storage.getMessages(['m1']), [undefined], 'message by id after clear');
      assert((await storage.kv.get('session')) === 'v', 'kv after clear');
      // Seq slots of cleared messages are free.
      await storage.write({ putMessages: [conformanceMessage('m2', 'c1', 1n)] });
    });

    test('clear takes effect in call order with writes', async (storage) => {
      const before = storage.write({
        putConversations: [conformanceConversation('c1')],
        putOutbox: [conformanceOutboxEntry('o1', 1)],
      });
      const cleared = storage.clear();
      const after = storage.write({ putConversations: [conformanceConversation('c2')] });
      await Promise.all([before, cleared, after]);
      assertEqual(
        (await storage.listConversations()).map((c) => c.id),
        ['c2'],
        'conversations after write, clear, write',
      );
      assertEqual(await storage.listOutbox(), [], 'outbox after write, clear, write');
    });

    if (options.reopen !== undefined) {
      const reopen = (storage: Storage): Promise<Storage> =>
        options.reopen?.(storage) ?? Promise.resolve(storage);
      test('committed data survives close and reopen', async (storage) => {
        await storage.kv.set('k', 'v');
        await storage.write({
          putConversations: [
            conformanceConversation('c1', { seqWatermark: 3n, seqApplied: [{ from: 5n, to: 6n }] }),
          ],
          putMessages: [conformanceMessage('m1', 'c1', 1n)],
          putOutbox: [conformanceOutboxEntry('o1', 1)],
        });
        const before = await snapshot(storage, ['c1']);
        await storage.close();
        const again = await reopen(storage);
        await again.open();
        assertEqual(await snapshot(again, ['c1']), before, 'after reopen');
        assert((await again.kv.get('k')) === 'v', 'kv after reopen');
        await again.close();
        await storage.open();
      });
    }
  });
}
