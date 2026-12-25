import { ACTIVITY_LOG_LIMIT } from './Storage.js';
import type {
  OutboxEntry,
  Storage,
  StoredActivity,
  StoredConversation,
  StoredMessage,
  StoredMessageLocal,
  StoredOperation,
  WriteBatch,
} from './Storage.js';

/**
 * Conformance suite of storage contract v3 (v2 tests plus the v3 fields). Every adapter runs it from its own test file:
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
  /**
   * A fresh store that holds `content` as an adapter of storage contract v1 (M2) left it, not
   * opened yet. When given, the suite checks the v1 → v2 upgrade rule on the first `open()`. An
   * adapter that never persists across versions (the memory one) has no upgrade and leaves it out.
   */
  createV1?(content: StorageV1Content): Promise<Storage>;
}

/** What a v1 store held: the v1 records (no v2 field set) and the key/value area. */
export interface StorageV1Content {
  conversations: StoredConversation[];
  messages: StoredMessage[];
  outbox: OutboxEntry[];
  kv: Readonly<Record<string, string>>;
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

export function conformanceOperation(
  opId: string,
  order: number,
  overrides: Partial<StoredOperation> = {},
): StoredOperation {
  return {
    opId,
    kind: 'addReaction',
    conversationId: 'c1',
    messageId: 'm1',
    emoji: '👍',
    createdAt: 1_725_540_000_000 + order,
    order,
    state: 'pending',
    ...overrides,
  };
}

export function conformanceActivity(
  messageId: string,
  order: number,
  overrides: Partial<StoredActivity> = {},
): StoredActivity {
  return {
    messageId,
    conversationId: 'c1',
    seq: BigInt(order),
    kind: 'mention',
    senderId: 'u-sender',
    createdAt: 1_725_540_000_000 + order,
    order,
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

/** {@link snapshot} plus the v2 records (locals of `localIds`, operations, Activity). */
async function snapshotV2(
  storage: Storage,
  conversationIds: readonly string[],
  localIds: readonly string[],
): Promise<unknown> {
  return {
    v1: await snapshot(storage, conversationIds),
    locals: await storage.getMessageLocals(localIds),
    operations: await storage.listOperations(),
    activity: await storage.listActivity({ limit: ACTIVITY_LOG_LIMIT }),
  };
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

  api.describe(`storage contract v2: ${adapterName}`, () => {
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
        heldSince: 1_725_540_000_457,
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

    registerV2Tests(test);
    registerDestroyTests(api, options);
    if (options.createV1 !== undefined) registerUpgradeTests(api, options);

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

type StorageTest = (name: string, body: (storage: Storage) => Promise<void>) => void;

const seqsOf = (rows: readonly StoredMessage[]): bigint[] => rows.map((m) => m.seq);

function registerV2Tests(test: StorageTest): void {
  test('v2: round-trips the M3 fields and the v2 records exactly, copied in and out', async (storage) => {
    const conversation = conformanceConversation('c1', {
      type: 'channel',
      teamId: 't1',
      visibility: 'private',
      general: false,
      topic: 'Konu',
      archived: true,
      mentionCount: 7,
      lastEveryoneSeq: INT64_MAX,
      muted: true,
      notifyLevel: 'mentions',
      mentionBase: { count: 2, seq: 9_007_199_254_740_993n },
      mentionSeqs: [9_007_199_254_740_995n, INT64_MAX],
      everyoneSeq: 12n,
      detachedRanges: [
        { from: 3n, to: 5n, usedAt: 1_725_540_000_001 },
        { from: 9n, to: INT64_MAX - 1n, usedAt: 1_725_540_000_002 },
      ],
      joinedAt: 1_725_540_000_003,
    });
    const reply = conformanceMessage('m2', 'c1', 2n, {
      parentId: 'm1',
      kind: 7,
      editedAt: 1_725_540_000_500,
      mentions: { userIds: ['u-a', 'u-b'], everyone: true },
      reactions: [
        { emoji: '👍', count: 9, userIds: ['u-a', 'u-b'] },
        { emoji: '👨‍👩‍👧', count: 1, userIds: ['u-c'] },
      ],
      deletedByModerator: true,
      // v3 (M4): a full attachment and a bare one (absent optionals stay absent).
      attachments: [
        {
          id: 'f1',
          name: 'Rapor ğüş.pdf',
          mediaType: 'image/png',
          size: 134_217_728,
          width: 65_535,
          height: 1,
          placeholder: 'LEHV6nWB2yk8pyo0adR*.7kCMdnj',
          state: 4,
          hasPreview: true,
        },
        { id: 'f2', name: 'a', mediaType: 'application/octet-stream', size: 1 },
      ],
    });
    const local: StoredMessageLocal = {
      id: 'm1',
      conversationId: 'c1',
      threadBase: { replyCount: 3, lastReplySeq: INT64_MAX, lastReplyAt: 1_725_540_000_600 },
      myReactions: [
        { emoji: '👍', reacted: true, rev: INT64_MAX },
        { emoji: '🎉', reacted: false, rev: 4n },
      ],
      seenRev: 9_007_199_254_740_993n,
    };
    const bareLocal: StoredMessageLocal = { id: 'gone', conversationId: 'c1' };
    const outbox = conformanceOutboxEntry('o1', 1, {
      parentId: 'm1',
      mentions: { userIds: ['u-a'], everyone: false },
      transmitted: false,
      attachments: [{ id: 'f3', name: 'b.txt', mediaType: 'text/plain', size: 5, state: 1 }],
    });
    const edit: StoredOperation = {
      opId: 'op1',
      kind: 'edit',
      conversationId: 'c1',
      messageId: 'm2',
      body: 'yeni',
      mentions: { userIds: ['u-b'], everyone: false },
      createdAt: 1_725_540_000_002,
      order: 2,
      state: 'acked',
      ackRev: INT64_MAX,
    };
    const byClientMsgId: StoredOperation = {
      opId: 'op2',
      kind: 'delete',
      conversationId: 'c1',
      clientMsgId: 'o1',
      createdAt: 1_725_540_000_003,
      order: 3,
      state: 'failed',
      error: 'ERROR_CODE_FORBIDDEN',
    };
    const activity = conformanceActivity('m2', 4, {
      kind: 'threadReply',
      parentId: 'm1',
      seq: INT64_MAX,
      unseen: true,
    });
    await storage.write({
      putConversations: [conversation],
      putMessages: [reply],
      putMessageLocals: [local, bareLocal],
      putOutbox: [outbox],
      putOperations: [edit, byClientMsgId],
      putActivity: [activity],
    });
    assertEqual(await storage.getConversation('c1'), conversation, 'conversation');
    assertEqual(await storage.getMessages(['m2']), [reply], 'message');
    assertEqual(
      await storage.getMessageLocals(['m1', 'nope', 'gone']),
      [local, undefined, bareLocal],
      'message locals',
    );
    assertEqual(await storage.listOutbox(), [outbox], 'outbox');
    assertEqual(await storage.listOperations(), [edit, byClientMsgId], 'operations');
    assertEqual(await storage.listActivity({ limit: 10 }), [activity], 'activity');

    // Copied in: mutate the arguments after the write.
    conversation.mentionSeqs?.push(1n);
    if (conversation.detachedRanges?.[0] !== undefined) conversation.detachedRanges[0].to = 99n;
    reply.mentions?.userIds.push('u-x');
    if (reply.reactions?.[0] !== undefined) reply.reactions[0].userIds.push('u-x');
    local.myReactions?.push({ emoji: '😀', reacted: true, rev: 1n });
    if (local.threadBase !== undefined) local.threadBase.replyCount = 99;
    outbox.mentions?.userIds.push('u-x');
    edit.mentions?.userIds.push('u-x');
    if (reply.attachments?.[0] !== undefined) reply.attachments[0].state = 2;
    if (outbox.attachments?.[0] !== undefined) outbox.attachments[0].state = 2;
    const c = await storage.getConversation('c1');
    assertEqual(c?.mentionSeqs, [9_007_199_254_740_995n, INT64_MAX], 'mentionSeqs copied on write');
    assertEqual(c?.detachedRanges?.[0]?.to, 5n, 'detachedRanges copied on write');
    const [m] = await storage.getMessages(['m2']);
    assertEqual(m?.mentions?.userIds, ['u-a', 'u-b'], 'mentions copied on write');
    assertEqual(m?.reactions?.[0]?.userIds, ['u-a', 'u-b'], 'reactions copied on write');
    const [l] = await storage.getMessageLocals(['m1']);
    assertEqual(l?.myReactions?.length, 2, 'myReactions copied on write');
    assertEqual(l?.threadBase?.replyCount, 3, 'threadBase copied on write');
    assertEqual((await storage.listOutbox())[0]?.mentions?.userIds, ['u-a'], 'outbox copied');
    assertEqual((await storage.listOperations())[0]?.mentions?.userIds, ['u-b'], 'op copied');
    assertEqual(m?.attachments?.[0]?.state, 4, 'attachments copied on write');
    assertEqual((await storage.listOutbox())[0]?.attachments?.[0]?.state, 1, 'outbox files copied');

    // Copied out: mutate the results.
    m?.reactions?.[0]?.userIds.push('u-y');
    l?.myReactions?.pop();
    if (c?.mentionBase !== undefined) c.mentionBase.count = 99;
    assertEqual(
      (await storage.getMessages(['m2']))[0]?.reactions?.[0]?.userIds,
      ['u-a', 'u-b'],
      'reactions copied on read',
    );
    assertEqual(
      (await storage.getMessageLocals(['m1']))[0]?.myReactions?.length,
      2,
      'myReactions copied on read',
    );
    assertEqual(
      (await storage.getConversation('c1'))?.mentionBase?.count,
      2,
      'mentionBase copied on read',
    );
  });

  test('v3 (M5): round-trips a call card, copied in and out; a row without one reads without one', async (storage) => {
    // MESSAGE_KIND_CALL is 3. A full card, a card that never became active (no duration), and a
    // call-kind row as a build before the card field wrote it (or a deleted card): no `call` key.
    const full = conformanceMessage('m1', 'c1', 1n, {
      body: '',
      kind: 3,
      call: {
        callId: 'call-1',
        kind: 2,
        outcome: 1,
        startedAt: 1_725_540_000_700,
        durationSeconds: 4_294_967_295,
      },
    });
    const bare = conformanceMessage('m2', 'c1', 2n, {
      body: '',
      kind: 3,
      call: { callId: 'call-2', kind: 1, outcome: 2, startedAt: 0 },
    });
    const old = conformanceMessage('m3', 'c1', 3n, { body: '', kind: 3 });
    await storage.write({
      putConversations: [conformanceConversation('c1')],
      putMessages: [full, bare, old],
    });
    const read = await storage.getMessages(['m1', 'm2', 'm3']);
    assertEqual(read, [full, bare, old], 'messages with and without a card');
    assert(read[1]?.call !== undefined && !('durationSeconds' in read[1].call), 'no duration key');
    assert(read[2] !== undefined && !('call' in read[2]), 'a row without a card has no call key');
    assertEqual(
      (await storage.listMessages('c1', { limit: 10 })).map((m) => m.call?.callId),
      ['call-1', 'call-2', undefined],
      'a window read carries the card',
    );

    if (full.call !== undefined) full.call.outcome = 9;
    const [again] = await storage.getMessages(['m1']);
    assertEqual(again?.call?.outcome, 1, 'card copied on write');
    if (again?.call !== undefined) again.call.callId = 'changed';
    assertEqual(
      (await storage.getMessages(['m1']))[0]?.call?.callId,
      'call-1',
      'card copied on read',
    );
  });

  test('v2: applies the parts of one batch in the contract order', async (storage) => {
    await storage.write({
      putConversations: [conformanceConversation('c1')],
      putMessages: [conformanceMessage('m1', 'c1', 1n), conformanceMessage('m2', 'c1', 2n)],
      putMessageLocals: [{ id: 'm1', conversationId: 'c1', seenRev: 1n }],
      putActivity: [conformanceActivity('m1', 1)],
    });
    // deleteConversations runs first: the puts of the same batch survive it.
    await storage.write({
      deleteConversations: ['c1'],
      putConversations: [conformanceConversation('c1', { seqWatermark: 3n })],
      putMessages: [conformanceMessage('m3', 'c1', 1n)],
      putMessageLocals: [{ id: 'm3', conversationId: 'c1', seenRev: 3n }],
      putActivity: [conformanceActivity('m3', 3)],
    });
    assertEqual(
      (await storage.getConversation('c1'))?.seqWatermark,
      3n,
      'conversation put after delete',
    );
    assertEqual(
      (await storage.listMessages('c1', { limit: 10 })).map((x) => x.id),
      ['m3'],
      'message put after delete',
    );
    assertEqual(
      await storage.getMessageLocals(['m1', 'm3']),
      [undefined, { id: 'm3', conversationId: 'c1', seenRev: 3n }],
      'locals: cascade, then put',
    );
    assertEqual(
      (await storage.listActivity({ limit: 10 })).map((a) => a.messageId),
      ['m3'],
      'activity: cascade, then put',
    );
    // deleteMessageSpans runs before putMessages: the freed slot takes another message.
    await storage.write({
      deleteMessageSpans: [{ conversationId: 'c1', from: 1n, to: 1n }],
      putMessages: [conformanceMessage('m4', 'c1', 1n)],
    });
    assertEqual(
      await storage.getMessages(['m3', 'm4']),
      [undefined, conformanceMessage('m4', 'c1', 1n)],
      'span delete, then put into the freed slot',
    );
    // Each delete runs before the put of its own kind: a put of the same key wins.
    await storage.write({
      putOutbox: [conformanceOutboxEntry('o1', 1)],
      putOperations: [conformanceOperation('op1', 2)],
    });
    await storage.write({
      deleteMessageLocals: ['m3'],
      putMessageLocals: [{ id: 'm3', conversationId: 'c1', seenRev: 4n }],
      deleteOutbox: ['o1'],
      putOutbox: [conformanceOutboxEntry('o1', 1, { transmitted: true })],
      deleteOperations: ['op1'],
      putOperations: [conformanceOperation('op1', 2, { state: 'acked', ackRev: 5n })],
      deleteActivity: ['m3'],
      putActivity: [conformanceActivity('m3', 3, { kind: 'everyone' })],
    });
    assertEqual((await storage.getMessageLocals(['m3']))[0]?.seenRev, 4n, 'local put wins');
    assertEqual((await storage.listOutbox())[0]?.transmitted, true, 'outbox put wins');
    assertEqual((await storage.listOperations())[0]?.ackRev, 5n, 'operation put wins');
    assertEqual(
      (await storage.listActivity({ limit: 1 }))[0]?.kind,
      'everyone',
      'activity put wins',
    );
    // And the deletes alone.
    await storage.write({
      deleteMessageLocals: ['m3', 'unknown'],
      deleteOperations: ['op1', 'unknown'],
      deleteActivity: ['m3', 'unknown'],
    });
    assertEqual(await storage.getMessageLocals(['m3']), [undefined], 'local deleted');
    assertEqual(await storage.listOperations(), [], 'operation deleted');
    assertEqual(await storage.listActivity({ limit: 10 }), [], 'activity deleted');
  });

  test('v2: a rejected batch changes none of its parts', async (storage) => {
    await storage.write({
      putConversations: [conformanceConversation('c1')],
      putMessages: [conformanceMessage('m1', 'c1', 1n), conformanceMessage('m2', 'c1', 2n)],
      putMessageLocals: [{ id: 'm1', conversationId: 'c1', seenRev: 1n }],
      putOutbox: [conformanceOutboxEntry('o1', 1)],
      putOperations: [conformanceOperation('op1', 2)],
      putActivity: [conformanceActivity('m1', 1)],
    });
    const before = await snapshotV2(storage, ['c1'], ['m1', 'm9']);
    await assertRejects(
      storage.write({
        deleteMessageSpans: [{ conversationId: 'c1', from: 2n, to: 2n }],
        putConversations: [conformanceConversation('c1', { seqWatermark: 9n })],
        // m9 takes m1's slot: m1 is neither deleted by the span nor moved by the batch.
        putMessages: [conformanceMessage('m9', 'c1', 1n)],
        deleteMessageLocals: ['m1'],
        putMessageLocals: [{ id: 'm9', conversationId: 'c1' }],
        deleteOutbox: ['o1'],
        deleteOperations: ['op1'],
        putOperations: [conformanceOperation('op9', 9)],
        deleteActivity: ['m1'],
        putActivity: [conformanceActivity('m9', 9)],
      }),
      'slot conflict in a batch with every v2 part',
    );
    assertEqual(
      await snapshotV2(storage, ['c1'], ['m1', 'm9']),
      before,
      'state after a rejected batch',
    );
  });

  test('v2: deleting a conversation cascades to its locals and Activity only', async (storage) => {
    await storage.write({
      putConversations: [conformanceConversation('c1'), conformanceConversation('c2')],
      putMessages: [conformanceMessage('m1', 'c1', 1n), conformanceMessage('m2', 'c2', 1n)],
      putMessageLocals: [
        { id: 'm1', conversationId: 'c1', seenRev: 1n },
        // A local of a message the store does not hold belongs to its conversation too.
        { id: 'x1', conversationId: 'c1', seenRev: 2n },
        { id: 'm2', conversationId: 'c2', seenRev: 1n },
      ],
      putOutbox: [conformanceOutboxEntry('o1', 1, { conversationId: 'c1' })],
      putOperations: [conformanceOperation('op1', 2, { conversationId: 'c1' })],
      putActivity: [
        conformanceActivity('m1', 1, { conversationId: 'c1' }),
        conformanceActivity('m2', 2, { conversationId: 'c2' }),
      ],
    });
    await storage.write({ deleteConversations: ['c1'] });
    assertEqual(
      (await storage.getMessageLocals(['m1', 'x1', 'm2'])).map((l) => l?.id),
      [undefined, undefined, 'm2'],
      'locals',
    );
    assertEqual(
      (await storage.listActivity({ limit: 10 })).map((a) => a.messageId),
      ['m2'],
      'activity',
    );
    assertEqual((await storage.listOutbox()).length, 1, 'outbox stays');
    assertEqual((await storage.listOperations()).length, 1, 'operations stay');
  });

  test('v2: span deletes remove the messages of the span only', async (storage) => {
    const messages: StoredMessage[] = [];
    for (let seq = 1n; seq <= 6n; seq += 1n) {
      messages.push(conformanceMessage(`a${seq.toString()}`, 'c1', seq));
      messages.push(conformanceMessage(`b${seq.toString()}`, 'c2', seq));
    }
    await storage.write({
      putMessages: messages,
      putMessageLocals: [{ id: 'a3', conversationId: 'c1', seenRev: 1n }],
      putActivity: [conformanceActivity('a3', 3)],
    });
    await storage.write({
      deleteMessageSpans: [
        { conversationId: 'c1', from: 2n, to: 3n },
        { conversationId: 'c1', from: 5n, to: 5n },
        { conversationId: 'c1', from: 100n, to: 200n },
        { conversationId: 'none', from: 1n, to: 9n },
      ],
    });
    assertEqual(seqsOf(await storage.listMessages('c1', { limit: 10 })), [1n, 4n, 6n], 'c1');
    assertEqual((await storage.listMessages('c2', { limit: 10 })).length, 6, 'c2 untouched');
    assertEqual((await storage.getMessageLocals(['a3']))[0]?.id, 'a3', 'local stays');
    assertEqual((await storage.listActivity({ limit: 1 }))[0]?.messageId, 'a3', 'activity stays');
  });

  test('v2: root and thread windows', async (storage) => {
    // Roots r1 (seq 1), r4 (4), r7 (7); replies of r1 at 2, 3, 5, 8; of r4 at 6.
    const messages: StoredMessage[] = [
      conformanceMessage('r1', 'c1', 1n),
      conformanceMessage('t2', 'c1', 2n, { parentId: 'r1' }),
      conformanceMessage('t3', 'c1', 3n, { parentId: 'r1' }),
      conformanceMessage('r4', 'c1', 4n),
      conformanceMessage('t5', 'c1', 5n, { parentId: 'r1' }),
      conformanceMessage('u6', 'c1', 6n, { parentId: 'r4' }),
      conformanceMessage('r7', 'c1', 7n),
      conformanceMessage('t8', 'c1', 8n, { parentId: 'r1' }),
      conformanceMessage('o1', 'c2', 1n),
      conformanceMessage('o2', 'c2', 2n, { parentId: 'r1' }),
    ];
    await storage.write({ putMessages: messages });
    const roots = async (
      q: Omit<Parameters<Storage['listMessages']>[1], 'roots'>,
    ): Promise<bigint[]> => seqsOf(await storage.listMessages('c1', { ...q, roots: true }));
    const thread = async (
      root: string,
      q: Parameters<Storage['listThread']>[2],
    ): Promise<bigint[]> => seqsOf(await storage.listThread('c1', root, q));
    assertEqual(await roots({ limit: 10 }), [1n, 4n, 7n], 'roots');
    assertEqual(await roots({ limit: 2 }), [4n, 7n], 'newest roots');
    assertEqual(await roots({ afterSeq: 1n, limit: 1 }), [4n], 'roots after');
    assertEqual(await roots({ beforeSeq: 7n, limit: 5 }), [1n, 4n], 'roots before');
    assertEqual(
      seqsOf(await storage.listMessages('c1', { limit: 3, roots: false })),
      [6n, 7n, 8n],
      'roots: false is the whole timeline',
    );
    assertEqual(await thread('r1', { limit: 10 }), [2n, 3n, 5n, 8n], 'thread r1');
    assertEqual(await thread('r1', { limit: 2 }), [5n, 8n], 'newest replies');
    assertEqual(await thread('r1', { afterSeq: 3n, limit: 1 }), [5n], 'replies after');
    assertEqual(await thread('r1', { beforeSeq: 5n, limit: 1 }), [3n], 'replies before');
    assertEqual(await thread('r4', { limit: 10 }), [6n], 'thread r4');
    assertEqual(await thread('r7', { limit: 10 }), [], 'a root without replies');
    assertEqual(
      seqsOf(await storage.listThread('c2', 'r1', { limit: 10 })),
      [2n],
      'a thread is read within its conversation',
    );
    // A message never changes its parent; a rewrite of the same message keeps it in its thread.
    await storage.write({
      putMessages: [conformanceMessage('t3', 'c1', 3n, { parentId: 'r1', rev: 2n, body: '' })],
    });
    assertEqual(await thread('r1', { limit: 10 }), [2n, 3n, 5n, 8n], 'thread after a rewrite');
  });

  test('v2: operations in queue order', async (storage) => {
    await storage.write({
      putOperations: [
        conformanceOperation('b', 20),
        conformanceOperation('a', 10),
        conformanceOperation('c', 30),
      ],
    });
    assertEqual(
      (await storage.listOperations()).map((o) => o.opId),
      ['a', 'b', 'c'],
      'order',
    );
  });

  test('v2: Activity pages newest first and keeps the newest items only', async (storage) => {
    const items = (from: number, to: number): StoredActivity[] => {
      const list: StoredActivity[] = [];
      for (let order = from; order <= to; order++)
        list.push(conformanceActivity(`m${order.toString()}`, order));
      return list;
    };
    await storage.write({ putActivity: items(1, 10) });
    const orders = async (query: Parameters<Storage['listActivity']>[0]): Promise<number[]> =>
      (await storage.listActivity(query)).map((a) => a.order);
    assertEqual(await orders({ limit: 3 }), [10, 9, 8], 'first page');
    assertEqual(await orders({ beforeOrder: 8, limit: 3 }), [7, 6, 5], 'next page');
    assertEqual(await orders({ beforeOrder: 2, limit: 3 }), [1], 'last page');
    assertEqual(await orders({ beforeOrder: 1, limit: 3 }), [], 'past the end');
    // The bound: a batch that crosses the limit drops the lowest orders in the same write.
    await storage.write({ putActivity: items(11, ACTIVITY_LOG_LIMIT + 5) });
    const all = await orders({ limit: ACTIVITY_LOG_LIMIT + 10 });
    assertEqual(all.length, ACTIVITY_LOG_LIMIT, 'bounded');
    assertEqual([all[0], all.at(-1)], [ACTIVITY_LOG_LIMIT + 5, 6], 'the newest stay');
    // Re-putting an item does not count twice; replacing one does not evict another.
    await storage.write({ putActivity: [conformanceActivity('m6', 6, { kind: 'everyone' })] });
    assertEqual(
      (await orders({ limit: ACTIVITY_LOG_LIMIT + 10 })).length,
      ACTIVITY_LOG_LIMIT,
      'same size',
    );
  });

  test('v2: clear drops the v2 records and keeps the key/value area', async (storage) => {
    await storage.kv.set('session', 'v');
    await storage.write({
      putMessageLocals: [{ id: 'm1', conversationId: 'c1', seenRev: 1n }],
      putOperations: [conformanceOperation('op1', 1)],
      putActivity: [conformanceActivity('m1', 1)],
    });
    await storage.clear();
    assertEqual(
      await snapshotV2(storage, ['c1'], ['m1']),
      {
        v1: { conversations: [], messages: [], outbox: [] },
        locals: [undefined],
        operations: [],
        activity: [],
      },
      'after clear',
    );
    assert((await storage.kv.get('session')) === 'v', 'kv after clear');
  });
}

async function fill(storage: Storage): Promise<void> {
  await storage.kv.set('session', 'v');
  await storage.write({
    putConversations: [conformanceConversation('c1')],
    putMessages: [conformanceMessage('m1', 'c1', 1n)],
    putMessageLocals: [{ id: 'm1', conversationId: 'c1', seenRev: 1n }],
    putOutbox: [conformanceOutboxEntry('o1', 1)],
    putOperations: [conformanceOperation('op1', 2)],
    putActivity: [conformanceActivity('m1', 1)],
  });
}

const EMPTY = {
  v1: { conversations: [], messages: [], outbox: [] },
  locals: [undefined],
  operations: [],
  activity: [],
};

function registerDestroyTests(api: ConformanceTestApi, options: StorageConformanceOptions): void {
  api.it('v2: destroy removes everything, the key/value area included', async () => {
    const storage = await options.create();
    await storage.open();
    try {
      await fill(storage);
      await storage.destroy();
      await storage.open();
      assertEqual(await snapshotV2(storage, ['c1'], ['m1']), EMPTY, 'after destroy and open');
      assertEqual(await storage.kv.keys(), [], 'kv after destroy');
      // The store works again after a destroy.
      await storage.write({ putConversations: [conformanceConversation('c2')] });
      assertEqual((await storage.listConversations()).length, 1, 'usable after destroy');
      if (options.reopen !== undefined) {
        await storage.destroy();
        const again = await options.reopen(storage);
        await again.open();
        assertEqual(
          await snapshotV2(again, ['c2'], ['m1']),
          EMPTY,
          'another instance after destroy',
        );
        assertEqual(await again.kv.keys(), [], 'kv of another instance after destroy');
        await again.close();
        await storage.open();
      }
    } finally {
      await storage.close();
      await options.dispose?.(storage);
    }
  });
}

function registerUpgradeTests(api: ConformanceTestApi, options: StorageConformanceOptions): void {
  const createV1 = (content: StorageV1Content): Promise<Storage> => {
    if (options.createV1 === undefined) throw new Error('no v1 store');
    return options.createV1(content);
  };
  api.it(
    'v2: the upgrade from v1 clears message state, resets the cursors, keeps the rest',
    async () => {
      const synced = conformanceConversation('c1', {
        type: 'dm',
        dmPeerId: 'u-peer',
        lastSeq: 9_007_199_254_740_993n,
        lastRev: 40n,
        lastReadSeq: 30n,
        visibleFromSeq: 6n,
        membersRev: 3n,
        lastMessageAt: 1_725_540_000_123,
        lastReceivedAt: 1_725_540_000_456,
        historyFrontier: 10n,
        seqWatermark: 20n,
        revWatermark: 15n,
        seqApplied: [{ from: 22n, to: 25n }],
        revApplied: [{ from: 17n, to: 17n }],
        membersStale: true,
      });
      const stub: StoredConversation = {
        ...conformanceConversation('c2', { synced: false, lastSeq: 8n, lastRev: 2n }),
        seqApplied: [{ from: 8n, to: 8n }],
        revApplied: [{ from: 2n, to: 2n }],
      };
      delete stub.type;
      delete stub.role;
      const pending = conformanceOutboxEntry('o1', 1);
      const failed = conformanceOutboxEntry('o2', 2, {
        state: 'failed',
        error: 'ERROR_CODE_FORBIDDEN',
      });
      const storage = await createV1({
        conversations: [synced, stub],
        messages: [conformanceMessage('m1', 'c1', 21n), conformanceMessage('m2', 'c2', 8n)],
        outbox: [pending, failed],
        kv: { session: 'token', 'device:id': 'd1' },
      });
      await storage.open();
      try {
        assertEqual(
          await storage.getConversation('c1'),
          {
            ...synced,
            historyFrontier: synced.lastSeq,
            seqWatermark: synced.lastSeq,
            revWatermark: synced.lastRev,
            seqApplied: [],
            revApplied: [],
          },
          'synced row: cursors as on a first load, the rest kept',
        );
        assertEqual(
          await storage.getConversation('c2'),
          {
            ...stub,
            historyFrontier: 0n,
            seqWatermark: 0n,
            revWatermark: 0n,
            seqApplied: [],
            revApplied: [],
          },
          'stub row: claims nothing',
        );
        assertEqual(await storage.getMessages(['m1', 'm2']), [undefined, undefined], 'messages');
        assertEqual(await storage.listMessages('c1', { limit: 10 }), [], 'message window');
        assertEqual(
          await storage.listOutbox(),
          [
            { ...pending, transmitted: true },
            { ...failed, transmitted: true },
          ],
          'outbox kept, every entry counted as transmitted',
        );
        assertEqual(await storage.listOperations(), [], 'operations');
        assertEqual(await storage.listActivity({ limit: 10 }), [], 'activity');
        assertEqual(await storage.getMessageLocals(['m1']), [undefined], 'locals');
        assert((await storage.kv.get('session')) === 'token', 'kv kept');
        assert((await storage.kv.get('device:id')) === 'd1', 'kv kept');
        // The freed slots take new messages; a second open does not upgrade again.
        await storage.write({ putMessages: [conformanceMessage('m9', 'c1', 21n)] });
        await storage.close();
        await storage.open();
        assertEqual(
          (await storage.listMessages('c1', { limit: 10 })).map((m) => m.id),
          ['m9'],
          'a v2 store opens without a second upgrade',
        );
      } finally {
        await storage.close();
        await options.dispose?.(storage);
      }
    },
  );
}
