import { create } from '@bufbuild/protobuf';
import { timestampFromMs } from '@bufbuild/protobuf/wkt';
import { ServerFrameSchema, WelcomeSchema } from '@yanki/protocol/v1';
import { createFakeClock, flush } from '@yanki/test-utils';
import { describe, expect, it } from 'vitest';
import type { ChatApi } from '../src/api/client.js';
import { MemoryStorage, SyncEngine } from '../src/index.js';
import type { StoredActivity, StoredMessage } from '../src/storage/Storage.js';

// docs/m3-plan.md P20 (hc): an Activity item of a reply that this device's own read report passed
// before the thread panel drew it is marked "passed unseen"; a cursor learned elsewhere marks
// nothing; the panel drawing the reply (or opening the item) removes the mark.

const USER = '0190f5b4-0000-7000-8000-000000000001';
const PEER = '0190f5b4-0000-7000-8000-000000000002';
const CONV = '0190f5b4-0000-7000-8000-0000000000c1';
const ROOT = id(1n);
const REPLY = id(2n);

function id(seq: bigint): string {
  return `0190f5b4-0000-7000-8000-${seq.toString().padStart(12, '0')}`;
}

function message(seq: bigint, extra: Partial<StoredMessage> = {}): StoredMessage {
  return {
    id: id(seq),
    conversationId: CONV,
    seq,
    rev: 0n,
    senderId: PEER,
    clientMsgId: id(seq + 1_000n),
    body: `m${seq.toString()}`,
    metadata: '',
    createdAt: 1_725_540_000_000 + Number(seq),
    ...extra,
  };
}

/**
 * The session's case: root 1, then reply 2 mentioning the user (the newest `seq` but one), then
 * root 3; nothing read yet; the reply's Activity item is in the log.
 */
async function seeded(): Promise<MemoryStorage> {
  const storage = new MemoryStorage();
  await storage.open();
  const item: StoredActivity = {
    messageId: REPLY,
    conversationId: CONV,
    seq: 2n,
    kind: 'mention',
    parentId: ROOT,
    senderId: PEER,
    createdAt: 1,
    order: 1,
  };
  await storage.write({
    putConversations: [
      {
        id: CONV,
        synced: true,
        type: 'channel',
        role: 'member',
        lastSeq: 3n,
        lastRev: 0n,
        lastReadSeq: 0n,
        visibleFromSeq: 1n,
        membersRev: 1n,
        historyFrontier: 0n,
        seqWatermark: 3n,
        revWatermark: 0n,
        seqApplied: [],
        revApplied: [],
        membersStale: false,
      },
    ],
    putMessages: [
      message(1n),
      message(2n, { parentId: ROOT, mentions: { userIds: [USER], everyone: false } }),
      message(3n),
    ],
    putActivity: [item],
  });
  return storage;
}

async function opened(storage: MemoryStorage) {
  const clock = createFakeClock();
  const api = {
    sync: () => Promise.resolve({ conversations: [], serverTime: 0 }),
  } as unknown as ChatApi;
  const engine = new SyncEngine({ storage, api, timers: clock, random: () => 0 });
  await engine.open(USER);
  const settle = async (): Promise<void> => {
    for (let i = 0; i < 20; i += 1) await flush();
  };
  await settle();
  const marked = async (): Promise<boolean> =>
    (await storage.listActivity({ limit: 10 }))[0]?.unseen === true;
  return { engine, settle, marked };
}

describe('Activity "passed unseen" (P20 (hc))', () => {
  it('marks a reply the read report passed undrawn, and the panel drawing it clears the mark', async () => {
    const storage = await seeded();
    const t = await opened(storage);
    await t.engine.markReadLocal(CONV, 3n);
    expect(t.engine.conversation(CONV)?.lastReadSeq).toBe(3n);
    expect(await t.marked()).toBe(true);
    expect(t.engine.unseenThreads()).toEqual(new Map([[ROOT, 'mention']]));

    // The mark is on the device's record: a reload keeps it.
    t.engine.dispose();
    const again = await opened(storage);
    expect(again.engine.unseenThreads()).toEqual(new Map([[ROOT, 'mention']]));

    again.engine.noteRepliesSeen([REPLY]);
    await again.settle();
    expect(await again.marked()).toBe(false);
    expect(again.engine.unseenThreads().size).toBe(0);
    again.engine.dispose();
  });

  it('sets no mark for a reply the panel drew before the cursor passed it', async () => {
    const t = await opened(await seeded());
    t.engine.noteRepliesSeen([REPLY]);
    await t.engine.markReadLocal(CONV, 3n);
    expect(await t.marked()).toBe(false);
    t.engine.dispose();
  });

  it('sets no mark for a reply the panel drew while its mark was being made', async () => {
    const t = await opened(await seeded());
    // The pass has picked the reply and is reading its message when the panel draws it.
    const read = t.engine.markReadLocal(CONV, 3n);
    t.engine.noteRepliesSeen([REPLY]);
    await read;
    await t.settle();
    expect(await t.marked()).toBe(false);
    expect(t.engine.unseenThreads().size).toBe(0);
    t.engine.dispose();
  });

  it('marks a pass made before the log was read once the read answers', async () => {
    const storage = await seeded();
    const listActivity = storage.listActivity.bind(storage);
    let answer = (): void => undefined;
    const held = new Promise<void>((resolve) => (answer = resolve));
    // The engine's read of the log's replies (not the open's one-item read) answers late.
    storage.listActivity = async (query) => {
      if (query.limit !== 1) await held;
      return listActivity(query);
    };
    const engine = new SyncEngine({
      storage,
      api: {} as ChatApi,
      timers: createFakeClock(),
      random: () => 0,
    });
    await engine.open(USER);
    // The report does not wait for the log's read.
    await engine.markReadLocal(CONV, 3n);
    expect(engine.conversation(CONV)?.lastReadSeq).toBe(3n);
    expect((await listActivity({ limit: 10 }))[0]?.unseen).toBeUndefined();
    answer();
    for (let i = 0; i < 20; i += 1) await flush();
    expect((await listActivity({ limit: 10 }))[0]?.unseen).toBe(true);
    engine.dispose();
  });

  it('sets no mark for a cursor learned from another device', async () => {
    const t = await opened(await seeded());
    t.engine.resume();
    await t.engine.handleOpen(create(WelcomeSchema, { userId: USER }));
    t.engine.handleFrame(
      create(ServerFrameSchema, {
        body: { case: 'readUpdated', value: { conversationId: CONV, lastReadSeq: 3n } },
      }),
    );
    await t.settle();
    expect(t.engine.conversation(CONV)?.lastReadSeq).toBe(3n);
    expect(await t.marked()).toBe(false);
    t.engine.dispose();
  });

  it('drops the mark when the reply is deleted (nothing is left to draw)', async () => {
    const t = await opened(await seeded());
    await t.engine.markReadLocal(CONV, 3n);
    expect(await t.marked()).toBe(true);
    t.engine.resume();
    await t.engine.handleOpen(create(WelcomeSchema, { userId: USER }));
    const reply = message(2n);
    t.engine.handleFrame(
      create(ServerFrameSchema, {
        body: {
          case: 'messageChanged',
          value: {
            message: {
              id: reply.id,
              conversationId: CONV,
              seq: 2n,
              rev: 1n,
              senderId: PEER,
              clientMsgId: reply.clientMsgId,
              body: '',
              metadata: '',
              parentId: ROOT,
              createdAt: timestampFromMs(reply.createdAt),
              deletedAt: timestampFromMs(reply.createdAt + 5),
            },
          },
        },
      }),
    );
    await t.settle();
    expect(await t.marked()).toBe(false);
    expect(t.engine.unseenThreads().size).toBe(0);
    t.engine.dispose();
  });
});
