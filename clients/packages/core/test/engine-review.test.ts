import { create } from '@bufbuild/protobuf';
import { timestampFromMs } from '@bufbuild/protobuf/wkt';
import { AckSchema, ServerFrameSchema, WelcomeSchema } from '@yanki/protocol/v1';
import type { ServerFrame } from '@yanki/protocol/v1';
import { createFakeClock, flush } from '@yanki/test-utils';
import { describe, expect, it } from 'vitest';
import type { ChatApi } from '../src/api/client.js';
import type { SyncConversation, SyncResult } from '../src/api/types.js';
import { MemoryStorage, SyncEngine, YankiApiError } from '../src/index.js';
import type { StoredMessage, WriteBatch } from '../src/storage/Storage.js';

const USER = '0190f5b4-0000-7000-8000-000000000001';
const PEER = '0190f5b4-0000-7000-8000-000000000002';
const CONV = '0190f5b4-0000-7000-8000-0000000000c1';

function messageId(seq: bigint): string {
  return `0190f5b4-0000-7000-8000-${seq.toString().padStart(12, '0')}`;
}

function message(seq: bigint): StoredMessage {
  return {
    id: messageId(seq),
    conversationId: CONV,
    seq,
    rev: 0n,
    senderId: PEER,
    clientMsgId: messageId(seq + 1_000n),
    body: `m${seq.toString()}`,
    metadata: '',
    createdAt: 1_725_540_000_000 + Number(seq),
  };
}

function row(lastSeq: bigint, visibleFromSeq = 1n): SyncConversation {
  return {
    id: CONV,
    type: 'group',
    role: 'member',
    lastSeq,
    lastRev: 0n,
    lastReadSeq: 0n,
    visibleFromSeq,
    membersRev: 1n,
  };
}

function appended(seq: bigint): ServerFrame {
  const m = message(seq);
  return create(ServerFrameSchema, {
    body: {
      case: 'messageAppended',
      value: {
        message: {
          id: m.id,
          conversationId: m.conversationId,
          seq: m.seq,
          rev: m.rev,
          senderId: m.senderId,
          clientMsgId: m.clientMsgId,
          body: m.body,
          metadata: m.metadata,
          createdAt: timestampFromMs(m.createdAt),
        },
      },
    },
  });
}

function replayComplete(throughSeq: bigint): ServerFrame {
  return create(ServerFrameSchema, {
    body: { case: 'replayComplete', value: { cursors: [{ conversationId: CONV, throughSeq }] } },
  });
}

/** A storage whose next writes can be made to fail. */
class FlakyStorage extends MemoryStorage {
  failWrites = 0;
  /** While set, writes wait for it (a slow store). */
  hold: Promise<void> | null = null;
  override async write(batch: WriteBatch): Promise<void> {
    if (this.hold !== null) await this.hold;
    if (this.failWrites > 0) {
      this.failWrites -= 1;
      return Promise.reject(new Error('disk full'));
    }
    return super.write(batch);
  }
}

/** A server that holds seqs 1..lastSeq of one conversation. */
function setup(serverLastSeq: bigint, storage = new FlakyStorage()) {
  const clock = createFakeClock();
  const server = { lastSeq: serverLastSeq, visibleFromSeq: 1n, historyReads: 0 };
  const api = {
    sync: (): Promise<SyncResult> =>
      Promise.resolve({
        conversations: [row(server.lastSeq, server.visibleFromSeq)],
        serverTime: 0,
      }),
    history: (_id: string, query: { afterSeq?: bigint; limit?: number } = {}) => {
      server.historyReads += 1;
      const from = (query.afterSeq ?? 0n) + 1n;
      const low = from > server.visibleFromSeq ? from : server.visibleFromSeq;
      const messages: StoredMessage[] = [];
      for (let seq = low; seq <= server.lastSeq; seq += 1n) messages.push(message(seq));
      return Promise.resolve({ messages, rangeFrom: low, rangeTo: server.lastSeq, hasMore: false });
    },
    changes: (_id: string, sinceRev: bigint) =>
      Promise.resolve({ changes: [], rangeFromRev: sinceRev + 1n, rangeToRev: sinceRev }),
  } as unknown as ChatApi;
  const engine = new SyncEngine({ storage, api, timers: clock, random: () => 0 });
  const settle = async (ms = 0): Promise<void> => {
    for (let i = 0; i < 10; i += 1) await flush();
    if (ms > 0) await clock.advanceAsync(ms);
    for (let i = 0; i < 10; i += 1) await flush();
  };
  const connect = async (): Promise<void> => {
    engine.resume();
    await engine.handleOpen(create(WelcomeSchema, { userId: USER }));
  };
  const seqs = async (): Promise<bigint[]> =>
    (await storage.listMessages(CONV, { afterSeq: 0n, limit: 1_000 })).map((m) => m.seq);
  return { clock, server, storage, engine, settle, connect, seqs };
}

describe('sync engine (review fixes)', () => {
  it('does not let ReplayComplete claim frames whose write failed', async () => {
    const t = setup(20n);
    await t.engine.open(USER);
    await t.engine.applySync({ conversations: [row(10n)], serverTime: 0 }, new Map());
    await t.connect();
    t.storage.failWrites = 1;
    for (let seq = 11n; seq <= 20n; seq += 1n) t.engine.handleFrame(appended(seq));
    await t.settle();
    t.engine.handleFrame(replayComplete(20n));
    await t.settle(10_000);
    expect(t.engine.conversation(CONV)?.seqWatermark).toBe(20n);
    expect(await t.seqs()).toEqual(Array.from({ length: 10 }, (_, i) => BigInt(i + 11)));
    t.engine.dispose();
  });

  it('does not let ReplayComplete claim frames a reset removed', async () => {
    const t = setup(20n);
    await t.engine.open(USER);
    await t.engine.applySync({ conversations: [row(10n)], serverTime: 0 }, new Map());
    await t.connect();
    for (let seq = 16n; seq <= 20n; seq += 1n) t.engine.handleFrame(appended(seq));
    await t.settle();
    // A /sync that left at lastSeq 18 raises the visibility frontier: the row is reset.
    t.server.visibleFromSeq = 12n;
    await t.engine.applySync({ conversations: [row(18n, 12n)], serverTime: 0 }, new Map());
    t.engine.handleFrame(replayComplete(20n));
    await t.settle(10_000);
    expect(t.engine.conversation(CONV)?.seqWatermark).toBe(20n);
    expect(await t.seqs()).toEqual([19n, 20n]);
    t.engine.dispose();
  });

  it('does not let ReplayComplete claim frames a ResyncRequired before it replaced', async () => {
    const t = setup(20n);
    await t.engine.open(USER);
    await t.engine.applySync({ conversations: [row(10n)], serverTime: 0 }, new Map());
    await t.connect();
    // The server dropped the replay frames 11..20 from this connection's queue (overflow).
    t.engine.handleFrame(
      create(ServerFrameSchema, {
        body: { case: 'resyncRequired', value: { conversationIds: [CONV] } },
      }),
    );
    t.engine.handleFrame(replayComplete(20n));
    await t.settle(10_000);
    expect(t.engine.conversation(CONV)?.seqWatermark).toBe(20n);
    expect(await t.seqs()).toEqual(Array.from({ length: 10 }, (_, i) => BigInt(i + 11)));

    // The same while the store is slow and the socket drops before the ReplayComplete is
    // applied: the next connection's Hello carries since 20 again, and the queued
    // ReplayComplete of the closed connection must not claim 21..24, which were dropped.
    t.server.lastSeq = 30n;
    let release = (): void => undefined;
    t.storage.hold = new Promise((resolve) => {
      release = resolve;
    });
    t.engine.handleFrame(
      create(ServerFrameSchema, {
        body: { case: 'resyncRequired', value: { conversationIds: [CONV] } },
      }),
    );
    t.engine.handleFrame(appended(25n));
    t.engine.handleFrame(replayComplete(30n));
    t.engine.handleDisconnect();
    t.engine.resume();
    const opened = t.engine.handleOpen(create(WelcomeSchema, { userId: USER }));
    t.storage.hold = null;
    release();
    await opened;
    // The new connection's replay of C never completes here: the fill waits for its gate.
    await t.settle(31_000);
    expect(t.engine.conversation(CONV)?.seqWatermark).toBe(30n);
    expect(await t.seqs()).toEqual(Array.from({ length: 20 }, (_, i) => BigInt(i + 11)));
    t.engine.dispose();
  });

  it('reads once for a hole the server does not close, and again when something new comes', async () => {
    const t = setup(10n);
    await t.engine.open(USER);
    await t.engine.applySync({ conversations: [row(10n)], serverTime: 0 }, new Map());
    // 11 is missing here and at the server the fill reads: the pass moves nothing. Its own page
    // must not count as news (it re-armed the fill at 0 ms, without end).
    t.engine.handleFrame(appended(12n));
    await t.settle(5_000);
    expect(t.server.historyReads).toBe(1);
    t.server.lastSeq = 13n;
    t.engine.handleFrame(appended(13n));
    await t.settle(5_000);
    expect(t.server.historyReads).toBe(2);
    expect(t.engine.conversation(CONV)?.seqWatermark).toBe(13n);
    t.engine.dispose();
  });

  it('closes a hole below a raised visibility frontier from an empty page', async () => {
    // Removed and added back without the history, both hints lost, nothing written since: the page
    // after 10 is empty and starts at 13.
    const t = setup(12n);
    await t.engine.open(USER);
    await t.engine.applySync({ conversations: [row(10n)], serverTime: 0 }, new Map());
    t.engine.handleFrame(appended(12n));
    t.server.visibleFromSeq = 13n;
    await t.settle(5_000);
    const c = t.engine.conversation(CONV);
    expect([c?.lastSeq, c?.historyFrontier, c?.seqWatermark, c?.seqApplied]).toEqual([
      12n,
      12n,
      12n,
      [],
    ]);
    t.engine.dispose();
  });

  it('resets a conversation the server restored below an applied span (rule 5)', async () => {
    const t = setup(12n);
    await t.engine.open(USER);
    await t.engine.applySync({ conversations: [row(10n)], serverTime: 0 }, new Map());
    t.engine.handleFrame(appended(15n));
    await t.settle();
    await t.engine.applySync({ conversations: [row(12n)], serverTime: 0 });
    await t.settle(5_000);
    const c = t.engine.conversation(CONV);
    expect([c?.lastSeq, c?.seqWatermark]).toEqual([12n, 12n]);
    expect(await t.seqs()).toEqual([]);
    expect(t.engine.idle).toBe(true);
    t.engine.dispose();
  });

  it("clears another user's store in open, before loading any of it", async () => {
    const storage = new FlakyStorage();
    const first = setup(10n, storage);
    await first.engine.open(PEER);
    await first.engine.applySync({ conversations: [row(10n)], serverTime: 0 }, new Map());
    await first.engine.writeOutbox({
      put: [
        {
          clientMsgId: messageId(9_999n),
          conversationId: CONV,
          body: 'x',
          metadata: '',
          order: 1,
          createdAt: 0,
          state: 'pending',
        },
      ],
    });
    first.engine.dispose();

    // Another writer's key (the signed-in session) survives the clear.
    await storage.kv.set('session', 'kept');
    // A crash after the clear, before the new owner is recorded: the old rows are already gone.
    const setOwner = storage.kv.set.bind(storage.kv);
    storage.kv.set = () => Promise.reject(new Error('process died'));
    await expect(setup(10n, storage).engine.open(USER)).rejects.toThrow('process died');
    storage.kv.set = setOwner;
    expect(await storage.listConversations()).toEqual([]);

    const second = setup(10n, storage);
    const outbox = await second.engine.open(USER);
    expect(second.engine.conversations()).toEqual([]);
    expect(outbox).toEqual([]);
    expect(second.engine.resume()).toEqual({ since: {}, sinceRev: {} });
    expect(await storage.kv.get('session')).toBe('kept');
    second.engine.dispose();
  });

  it('does not bring back an outbox entry whose delete was queued before its transmitted mark', async () => {
    const t = setup(0n);
    await t.engine.open(USER);
    const entry = {
      clientMsgId: messageId(9_998n),
      conversationId: CONV,
      body: 'x',
      metadata: '',
      order: 1,
      createdAt: 0,
      state: 'pending' as const,
      transmitted: false,
    };
    await t.engine.writeOutbox({ put: [entry] });
    // The user deletes the unsent message while a transmission is about to mark it.
    const removed = t.engine.writeOutbox({ delete: [entry.clientMsgId] });
    const marked = t.engine.markTransmitted({ ...entry, transmitted: true });
    await removed;
    expect(await marked).toBe(false);
    expect(await t.storage.listOutbox()).toEqual([]);
    t.engine.dispose();
  });

  it('names an operation queued on a clientMsgId whose message a page already stored (rule 3)', async () => {
    const t = setup(10n);
    await t.engine.open(USER);
    await t.engine.applySync({ conversations: [row(10n)], serverTime: 0 }, new Map());
    const clientMsgId = messageId(9_997n);
    await t.engine.writeOutbox({
      put: [
        {
          clientMsgId,
          conversationId: CONV,
          body: 'mine',
          metadata: '',
          order: 1,
          createdAt: 0,
          state: 'pending',
          transmitted: true,
        },
      ],
    });
    // The send's Ack was lost; a history page brings the own message first.
    const own: StoredMessage = { ...message(10n), senderId: USER, clientMsgId, body: 'mine' };
    await t.engine.applyHistoryPage(
      CONV,
      { beforeSeq: 11n, limit: 10 },
      { messages: [own], rangeFrom: 10n, rangeTo: 10n, hasMore: true },
    );
    const edit = {
      kind: 'edit' as const,
      conversationId: CONV,
      createdAt: 0,
      state: 'pending' as const,
    };
    await t.engine.writeQueue({
      putOperations: [{ ...edit, opId: 'op-1', clientMsgId, body: 'first', order: 2 }],
    });
    await t.engine.writeQueue({
      putOperations: [{ ...edit, opId: 'op-2', messageId: own.id, body: 'second', order: 3 }],
    });
    // Both name the message, in queue order: the first cannot wait for an Ack and fall behind.
    expect(
      t.engine.operations().map((op) => [op.opId, op.messageId, op.clientMsgId, op.body]),
    ).toEqual([
      ['op-1', own.id, undefined, 'first'],
      ['op-2', own.id, undefined, 'second'],
    ]);
    expect((await t.storage.listOperations()).find((op) => op.opId === 'op-1')).not.toHaveProperty(
      'clientMsgId',
    );
    t.engine.dispose();
  });

  it('removes operations a store from before P20 (be) still holds as failed', async () => {
    const storage = new FlakyStorage();
    await storage.open();
    await storage.write({
      putOperations: [
        {
          opId: 'op-old',
          kind: 'edit',
          conversationId: CONV,
          messageId: messageId(1n),
          body: 'x',
          createdAt: 0,
          order: 1,
          state: 'failed',
          error: 'ERROR_CODE_FORBIDDEN',
        },
      ],
    });
    const t = setup(0n, storage);
    await t.engine.open(USER);
    expect(t.engine.operations()).toEqual([]);
    expect(await storage.listOperations()).toEqual([]);
    t.engine.dispose();
  });

  it('writes nothing after dispose: a late page is refused and flush waits only for the queue', async () => {
    const storage = new FlakyStorage();
    const t = setup(0n, storage);
    await t.engine.open(USER);
    await t.engine.applySync({ conversations: [row(10n)], serverTime: 0 }, new Map());
    let release = (): void => undefined;
    storage.hold = new Promise<void>((resolve) => {
      release = resolve;
    });
    // A write in flight when the app shuts down, then a page that answers afterwards.
    const inFlight = t.engine.applyHistoryPage(
      CONV,
      { beforeSeq: 11n, limit: 10 },
      {
        messages: [message(10n)],
        rangeFrom: 10n,
        rangeTo: 10n,
        hasMore: true,
      },
    );
    t.engine.dispose();
    let flushed = false;
    const flush = t.engine.flush().then(() => {
      flushed = true;
    });
    await t.settle();
    expect(flushed).toBe(false);
    release();
    storage.hold = null;
    await inFlight;
    await flush;
    const late = t.engine.applyHistoryPage(
      CONV,
      { beforeSeq: 10n, limit: 10 },
      {
        messages: [message(9n)],
        rangeFrom: 9n,
        rangeTo: 9n,
        hasMore: true,
      },
    );
    await expect(late).rejects.toThrow('disposed');
    expect(await t.seqs()).toEqual([10n]);
  });

  it('finds "my thread" replies for Activity from a scan, from its own record and not above the old store', async () => {
    const storage = new FlakyStorage();
    // Held before this session: root 1 of a peer with an own reply (2), and root 3 of a peer.
    const ownReply = { ...message(2n), senderId: USER, parentId: messageId(1n) };
    await storage.open();
    await storage.write({
      putConversations: [
        {
          id: CONV,
          synced: true,
          type: 'group',
          role: 'member',
          lastSeq: 3n,
          lastRev: 0n,
          lastReadSeq: 3n,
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
      putMessages: [message(1n), ownReply, message(3n)],
    });
    const t = setup(3n, storage);
    await t.engine.open(USER);
    await t.connect();
    const reply = (seq: bigint, parent: bigint, sender = PEER): ServerFrame => {
      const frame = appended(seq);
      if (frame.body.case !== 'messageAppended' || frame.body.value.message === undefined)
        throw new Error('unreachable');
      frame.body.value.message.parentId = messageId(parent);
      frame.body.value.message.senderId = sender;
      return frame;
    };
    const kinds = async (): Promise<string[]> =>
      (await t.engine.listActivity({ limit: 10 }))
        .map((a) => `${a.seq.toString()}:${a.kind}`)
        .reverse();
    t.engine.handleFrame(reply(4n, 1n)); // root 1 holds an own reply from before: scanned
    t.engine.handleFrame(reply(5n, 3n)); // root 3: scanned, none
    t.engine.handleFrame(appended(6n)); // a new root of a peer, above the old store
    await t.settle();
    t.engine.handleFrame(reply(7n, 6n)); // not mine, no scan needed
    await t.settle();
    t.engine.handleFrame(reply(8n, 6n, USER)); // the user replies (another device)
    await t.settle();
    t.engine.handleFrame(reply(9n, 6n)); // now it is the user's thread, from the record
    t.engine.handleFrame(reply(10n, 3n)); // still not
    await t.settle();
    expect(await kinds()).toEqual(['4:threadReply', '9:threadReply']);
    t.engine.dispose();
  });

  it('reads an acknowledged own message below the history frontier before it stores it', async () => {
    // The first Ack was lost, the message was changed, and the conversation was then first seen in
    // a /sync whose lastRev covers the change: no hole will ever bring it.
    const clientMsgId = '0190f5b4-0000-7000-8000-00000000abce';
    const now: StoredMessage = {
      ...message(5n),
      senderId: USER,
      clientMsgId,
      rev: 3n,
      body: '',
      deletedAt: 1_725_540_000_100,
    };
    // The first read is refused with a wait; the later refusals say nothing about one.
    const refusals = [
      new YankiApiError({ reason: 'http', status: 429, message: 'Slow down', retryAfterMs: 5_000 }),
    ];
    const clock = createFakeClock();
    const queries: unknown[] = [];
    const storage = new MemoryStorage();
    const engine = new SyncEngine({
      storage,
      api: {
        history: (_id: string, query: unknown) => {
          queries.push(query);
          const refusal = refusals.shift();
          if (refusal !== undefined) return Promise.reject(refusal);
          return Promise.resolve({ messages: [now], rangeFrom: 5n, rangeTo: 5n, hasMore: true });
        },
      } as unknown as ChatApi,
      timers: clock,
      random: () => 0,
    });
    await engine.open(USER);
    await engine.handleOpen(create(WelcomeSchema, { userId: USER }));
    const entry = {
      clientMsgId,
      conversationId: CONV,
      body: 'mine',
      metadata: '',
      order: 1,
      createdAt: 0,
      state: 'pending' as const,
      transmitted: true,
    };
    await engine.writeOutbox({ put: [entry] });
    const synced = { ...row(5n), lastRev: 3n };
    await engine.applySync({ conversations: [synced], serverTime: 0 }, new Map());
    const ack = create(AckSchema, { id: now.id, seq: 5n });

    // A refused read stores nothing and is made again with the same Ack, not before the server's
    // retryAfterMs: the message is not sent again for it.
    const applied = engine.applySendAck(entry, ack);
    await clock.advanceAsync(4_900);
    expect(queries).toHaveLength(1);
    expect(await storage.listOutbox()).toHaveLength(1);
    expect(await storage.getMessages([now.id])).toEqual([undefined]);
    await clock.advanceAsync(200);
    await applied;
    expect(await storage.listOutbox()).toEqual([]);
    expect(await storage.getMessages([now.id])).toEqual([now]);

    // Held now (and every Ack above the frontier): no read.
    await engine.applySendAck(entry, ack);
    await engine.applySendAck(entry, create(AckSchema, { id: messageId(6n), seq: 6n }));
    expect(queries).toEqual([
      { beforeSeq: 6n, limit: 1 },
      { beforeSeq: 6n, limit: 1 },
    ]);
    engine.dispose();
  });
});

describe('mention base: on an equal seq the reset point wins (P20 bd)', () => {
  const base = (t: ReturnType<typeof setup>): unknown => t.engine.conversation(CONV)?.mentionBase;
  const synced = (lastSeq: bigint, mentionCount?: number, lastReadSeq = 0n): SyncResult => ({
    conversations: [
      { ...row(lastSeq), lastReadSeq, ...(mentionCount === undefined ? {} : { mentionCount }) },
    ],
    serverTime: 0,
  });

  it('in every order of a /sync row and a read to the end', async () => {
    const t = setup(5n);
    await t.engine.open(USER);
    await t.engine.applySync(synced(5n, 2));
    expect(base(t)).toEqual({ count: 2, seq: 5n });
    // Read to the end with nothing newer held: a reset point at the row's own seq, at once.
    await t.engine.markReadAcked(CONV, 5n);
    expect(base(t)).toEqual({ count: 0, seq: 5n });
    // A /sync read before the reset arrives late: the old count does not come back.
    await t.engine.applySync(synced(5n, 2, 2n));
    expect(base(t)).toEqual({ count: 0, seq: 5n });
    // One read after it carries 0 anyway.
    await t.engine.applySync(synced(5n, 0, 5n));
    expect(base(t)).toEqual({ count: 0, seq: 5n });
    t.engine.dispose();
  });

  it('for a read on another device and an own root, before or after the row', async () => {
    const t = setup(6n);
    await t.engine.open(USER);
    await t.engine.applySync(synced(5n, 1));
    await t.connect();
    // Another device read to the end (ReadUpdated), then a /sync from before it.
    t.engine.handleFrame(
      create(ServerFrameSchema, {
        body: { case: 'readUpdated', value: { conversationId: CONV, lastReadSeq: 5n } },
      }),
    );
    await t.settle();
    await t.engine.applySync(synced(5n, 1));
    expect(base(t)).toEqual({ count: 0, seq: 5n });
    // An own root from another device at 6 is a reset point; a row at 6 cannot undo it.
    const own = appended(6n);
    if (own.body.case === 'messageAppended' && own.body.value.message !== undefined)
      own.body.value.message.senderId = USER;
    t.engine.handleFrame(own);
    await t.settle();
    expect(base(t)).toEqual({ count: 0, seq: 6n });
    await t.engine.applySync(synced(6n, 3, 2n));
    expect([base(t), t.engine.conversation(CONV)?.lastReadSeq]).toEqual([
      { count: 0, seq: 6n },
      6n,
    ]);
    t.engine.dispose();
  });

  it('but a row of a node below level 3 (no mentionCount) is no reset point', async () => {
    const t = setup(5n);
    await t.engine.open(USER);
    await t.engine.applySync(synced(5n));
    expect(base(t)).toEqual({ count: 0, seq: 5n });
    await t.engine.applySync(synced(5n, 2));
    expect(base(t)).toEqual({ count: 2, seq: 5n });
    t.engine.dispose();
  });
});

describe('a 429 of /sync or of a fill (docs/protocol.md "Akış denetimi")', () => {
  const rateLimited = (): YankiApiError =>
    new YankiApiError({
      reason: 'http',
      message: 'rate limited',
      status: 429,
      code: 'rate_limited',
      retryAfterMs: 5_000,
    });

  /**
   * One conversation 3 revs ahead; the first `/sync` or the first `/changes` is answered 429 with
   * `retryAfterMs` 5 s. The engine's own first backoff is 800 ms (random 0), so a retry 5 s later
   * comes from the answer.
   */
  function setup429(first: 'sync' | 'changes') {
    const clock = createFakeClock();
    const at = { sync: [] as number[], changes: [] as number[] };
    const api = {
      sync: (): Promise<SyncResult> => {
        at.sync.push(clock.now());
        if (first === 'sync' && at.sync.length === 1) return Promise.reject(rateLimited());
        return Promise.resolve({ conversations: [{ ...row(0n), lastRev: 3n }], serverTime: 0 });
      },
      history: () => Promise.resolve({ messages: [], rangeFrom: 1n, rangeTo: 0n, hasMore: false }),
      changes: (_id: string, sinceRev: bigint) => {
        at.changes.push(clock.now());
        if (first === 'changes' && at.changes.length === 1) return Promise.reject(rateLimited());
        return Promise.resolve({
          changes: [],
          rangeFromRev: sinceRev + 1n,
          rangeToRev: 3n,
          hasMore: false,
        });
      },
    } as unknown as ChatApi;
    const engine = new SyncEngine({
      storage: new MemoryStorage(),
      api,
      timers: clock,
      random: () => 0,
    });
    const settle = async (ms: number): Promise<void> => {
      for (let i = 0; i < 10; i += 1) await flush();
      await clock.advanceAsync(ms);
      for (let i = 0; i < 10; i += 1) await flush();
    };
    const connect = async (): Promise<void> => {
      await engine.open(USER);
      // Known at rev 0 before the reconnect: the /sync's lastRev 3 is a hole the fill reads.
      await engine.applySync({ conversations: [row(0n)], serverTime: 0 }, new Map());
      engine.resume();
      await engine.handleOpen(create(WelcomeSchema, { userId: USER }));
    };
    return { engine, at, settle, connect };
  }

  it('retries /sync no earlier than retryAfterMs, although its own backoff is shorter', async () => {
    const t = setup429('sync');
    await t.connect();
    await t.settle(1);
    expect(t.at.sync).toHaveLength(1);
    // A reconcile asks for a /sync at once: it still waits for the answer's 5 s.
    void t.engine.reconcile();
    for (let i = 0; i < 20; i += 1) await t.settle(500);
    expect(t.at.sync.length).toBeGreaterThanOrEqual(2);
    expect((t.at.sync[1] ?? 0) - (t.at.sync[0] ?? 0)).toBeGreaterThanOrEqual(5_000);
    t.engine.dispose();
  });

  it('retries a fill no earlier than retryAfterMs', async () => {
    const t = setup429('changes');
    await t.connect();
    // No ReplayComplete comes: the fill starts when the replay gate (30 s) gives up.
    for (let i = 0; i < 90; i += 1) await t.settle(500);
    expect(t.at.changes).toHaveLength(2);
    expect((t.at.changes[1] ?? 0) - (t.at.changes[0] ?? 0)).toBeGreaterThanOrEqual(5_000);
    expect(t.engine.conversation(CONV)?.revWatermark).toBe(3n);
    t.engine.dispose();
  });

  it('a fill that waited for a fill slot does not start inside the floor another fill set', async () => {
    const clock = createFakeClock();
    const other = '0190f5b4-0000-7000-8000-0000000000c2';
    const changesAt: number[] = [];
    const api = {
      sync: (): Promise<SyncResult> =>
        Promise.resolve({
          conversations: [
            { ...row(0n), lastRev: 3n },
            { ...row(0n), id: other, lastRev: 3n },
          ],
          serverTime: 0,
        }),
      history: () => Promise.resolve({ messages: [], rangeFrom: 1n, rangeTo: 0n, hasMore: false }),
      changes: (_id: string, sinceRev: bigint) => {
        changesAt.push(clock.now());
        if (changesAt.length === 1) {
          // The 429 comes 100 ms later, while the second fill waits for the slot.
          return new Promise((_resolve, reject) => {
            clock.setTimeout(() => {
              reject(rateLimited());
            }, 100);
          });
        }
        return Promise.resolve({
          changes: [],
          rangeFromRev: sinceRev + 1n,
          rangeToRev: 3n,
          hasMore: false,
        });
      },
    } as unknown as ChatApi;
    // One fill slot: the second fill waits for it while the first gets the 429.
    const engine = new SyncEngine({
      storage: new MemoryStorage(),
      api,
      timers: clock,
      random: () => 0,
      tuning: { maxConcurrentFills: 1 },
    });
    await engine.open(USER);
    await engine.applySync(
      { conversations: [row(0n), { ...row(0n), id: other }], serverTime: 0 },
      new Map(),
    );
    engine.resume();
    await engine.handleOpen(create(WelcomeSchema, { userId: USER }));
    for (let i = 0; i < 90; i += 1) {
      for (let j = 0; j < 10; j += 1) await flush();
      await clock.advanceAsync(500);
    }
    expect(changesAt.length).toBeGreaterThanOrEqual(3);
    for (const at of changesAt.slice(1)) {
      expect(at - (changesAt[0] ?? 0)).toBeGreaterThanOrEqual(100 + 5_000);
    }
    engine.dispose();
  });
});
