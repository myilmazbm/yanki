import { create } from '@bufbuild/protobuf';
import { timestampFromMs } from '@bufbuild/protobuf/wkt';
import { AckSchema, ServerFrameSchema, WelcomeSchema } from '@yanki/protocol/v1';
import { createFakeClock, flush } from '@yanki/test-utils';
import { describe, expect, it } from 'vitest';
import type { ChatApi } from '../src/api/client.js';
import { MemoryStorage, SyncEngine } from '../src/index.js';
import type { OutboxEntry, StoredActivity, StoredMessage } from '../src/storage/Storage.js';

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
  return { engine, settle, marked, storage };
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
    const storage = await seeded();
    const t = await opened(storage);
    // The pass has picked the reply and is reading its message when the panel draws it.
    const getMessages = storage.getMessages.bind(storage);
    let answer = (): void => undefined;
    let asked = false;
    const held = new Promise<void>((resolve) => (answer = resolve));
    storage.getMessages = async (ids) => {
      asked = true;
      await held;
      return getMessages(ids);
    };
    const read = t.engine.markReadLocal(CONV, 3n);
    await t.settle();
    expect(asked).toBe(true);
    t.engine.noteRepliesSeen([REPLY]);
    answer();
    await read;
    await t.settle();
    expect(await t.marked()).toBe(false);
    expect(t.engine.unseenThreads().size).toBe(0);
    t.engine.dispose();
  });

  it('reads the log again when its first read failed, so the report still marks', async () => {
    const storage = await seeded();
    const listActivity = storage.listActivity.bind(storage);
    let fail = true;
    // The engine's read of the log's replies (not the open's one-item read) fails once.
    storage.listActivity = (query) => {
      if (query.limit === 1 || !fail) return listActivity(query);
      fail = false;
      return Promise.reject(new Error('read failed'));
    };
    const t = await opened(storage);
    await t.engine.markReadLocal(CONV, 3n);
    expect(await t.marked()).toBe(true);
    t.engine.dispose();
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

  // P20 (hd) (a): this device's own root moves the cursor too and passes the replies the same way.
  const OWN_ROOT = id(4n);
  const entry: OutboxEntry = {
    clientMsgId: id(4_000n),
    conversationId: CONV,
    body: 'own root',
    metadata: '',
    createdAt: 1,
    order: 1,
    state: 'pending',
    transmitted: true,
  };
  const ownRootFrame = (clientMsgId: string) =>
    create(ServerFrameSchema, {
      body: {
        case: 'messageAppended',
        value: {
          message: {
            id: OWN_ROOT,
            conversationId: CONV,
            seq: 4n,
            senderId: USER,
            clientMsgId,
            body: 'own root',
            metadata: '',
            createdAt: timestampFromMs(1_725_540_000_004),
          },
        },
      },
    });

  it("marks the replies this device's own send passes undrawn, not a drawn one", async () => {
    const t = await opened(await seeded());
    await t.engine.applySendAck(entry, create(AckSchema, { id: OWN_ROOT, seq: 4n }));
    expect(t.engine.conversation(CONV)?.lastReadSeq).toBe(4n);
    expect(await t.marked()).toBe(true);
    expect(t.engine.unseenThreads()).toEqual(new Map([[ROOT, 'mention']]));
    t.engine.dispose();

    const drawn = await opened(await seeded());
    drawn.engine.noteRepliesSeen([REPLY]);
    await drawn.engine.applySendAck(entry, create(AckSchema, { id: OWN_ROOT, seq: 4n }));
    expect(drawn.engine.conversation(CONV)?.lastReadSeq).toBe(4n);
    expect(await drawn.marked()).toBe(false);
    drawn.engine.dispose();
  });

  it("marks on this device's own event before its Ack, never on another device's send", async () => {
    // Another device's root: the cursor moves, the mark is not set.
    const other = await opened(await seeded());
    other.engine.resume();
    await other.engine.handleOpen(create(WelcomeSchema, { userId: USER }));
    other.engine.handleFrame(ownRootFrame(id(5_000n)));
    await other.settle();
    expect(other.engine.conversation(CONV)?.lastReadSeq).toBe(4n);
    expect(await other.marked()).toBe(false);
    other.engine.dispose();

    // This device's own event comes before its Ack (no order between them): the entry is in the
    // outbox, so the send is this device's.
    const t = await opened(await seeded());
    await t.engine.writeOutbox({ put: [entry] });
    t.engine.resume();
    await t.engine.handleOpen(create(WelcomeSchema, { userId: USER }));
    t.engine.handleFrame(ownRootFrame(entry.clientMsgId));
    await t.settle();
    expect(t.engine.conversation(CONV)?.lastReadSeq).toBe(4n);
    expect(await t.marked()).toBe(true);
    t.engine.dispose();
  });

  it("marks the log's replies an own send passed before the log was read, once it is", async () => {
    const storage = await seeded();
    const listActivity = storage.listActivity.bind(storage);
    let answer = (): void => undefined;
    const held = new Promise<void>((resolve) => (answer = resolve));
    // The engine's read of the log's replies (not the open's one-item read) is slow.
    storage.listActivity = async (query) => {
      if (query.limit !== 1) await held;
      return listActivity(query);
    };
    const t = await opened(storage);
    // The send's write does not wait for the read.
    await t.engine.applySendAck(entry, create(AckSchema, { id: OWN_ROOT, seq: 4n }));
    expect(t.engine.conversation(CONV)?.lastReadSeq).toBe(4n);
    expect((await listActivity({ limit: 10 }))[0]?.unseen).not.toBe(true);
    answer();
    await t.settle();
    expect(await t.marked()).toBe(true);
    t.engine.dispose();
  });

  it('marks a reply stored in the same write as the own root that passes it', async () => {
    // A mention reply (seq 4) and this device's own root (seq 5) come in one batch of frames:
    // the reply's item is decided in the write that moves the cursor over it.
    const NEW_REPLY = id(6n);
    const frame = (seq: bigint, extra: Record<string, unknown>) =>
      create(ServerFrameSchema, {
        body: {
          case: 'messageAppended',
          value: {
            message: {
              conversationId: CONV,
              seq,
              metadata: '',
              createdAt: timestampFromMs(1_725_540_000_000 + Number(seq)),
              ...extra,
            },
          },
        },
      });
    const t = await opened(await seeded());
    await t.engine.writeOutbox({ put: [entry] });
    t.engine.resume();
    await t.engine.handleOpen(create(WelcomeSchema, { userId: USER }));
    // The older reply was drawn (only the new one is in question); its op, queued first, holds
    // the queue while both frames are queued behind it, so they are applied in one write.
    t.engine.noteRepliesSeen([REPLY]);
    t.engine.handleFrame(
      frame(4n, {
        id: NEW_REPLY,
        senderId: PEER,
        clientMsgId: id(6_000n),
        body: 'reply',
        parentId: ROOT,
        mentions: { userIds: [USER], everyone: false },
      }),
    );
    t.engine.handleFrame(
      frame(5n, { id: id(7n), senderId: USER, clientMsgId: entry.clientMsgId, body: 'own root' }),
    );
    await t.settle();
    expect(t.engine.conversation(CONV)?.lastReadSeq).toBe(5n);
    const items = await t.storage.listActivity({ limit: 10 });
    expect(items.find((item) => item.messageId === NEW_REPLY)?.unseen).toBe(true);
    expect(items.find((item) => item.messageId === REPLY)?.unseen).not.toBe(true);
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
