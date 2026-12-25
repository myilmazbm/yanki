import type { ClientFrameJson } from '@yanki/protocol/v1';
import { ErrorCode } from '@yanki/protocol/v1';
import type { FakeClock, MemoryServer } from '@yanki/test-utils';
import { createFakeClock, flush, startMemoryServer } from '@yanki/test-utils';
import { describe, expect, it } from 'vitest';
import { createChatClient, MemoryStorage } from '../src/index.js';
import type { ChatClient, HttpFetch } from '../src/index.js';
import { seededRandom } from './helpers.js';

const USER = '0190f0a1-0000-7000-8000-00000000a11c';
const C1 = '0190f0a1-0000-7000-8000-0000000000c1';
const PEER = '0190f0a1-0000-7000-8000-00000000b0b0';
const OTHER = '0190f0a1-0000-7000-8000-00000000c0c0';

/** The server's cursors of the group when set; otherwise both are the committed count. */
interface SyncRow {
  lastSeq?: number;
  lastReadSeq?: number;
}

/**
 * `/sync` lists the one group with the server's current lastSeq; every other call hangs
 * (nothing else is under test here).
 */
const syncFetch =
  (committed: readonly string[], row: SyncRow): HttpFetch =>
  (url) =>
    url.endsWith('/api/v1/sync')
      ? Promise.resolve({
          status: 200,
          headers: { get: () => null },
          text: () =>
            Promise.resolve(
              JSON.stringify({
                conversations: [
                  {
                    id: C1,
                    type: 'group',
                    role: 'member',
                    lastSeq: (row.lastSeq ?? committed.length).toString(),
                    lastRev: '0',
                    lastReadSeq: (row.lastReadSeq ?? committed.length).toString(),
                    visibleFromSeq: '1',
                    membersRev: '1',
                  },
                ],
                serverTime: '2026-11-29T09:00:00Z',
              }),
            ),
        })
      : new Promise(() => undefined);

interface Setup {
  server: MemoryServer;
  clock: FakeClock;
  storage: MemoryStorage;
  /** Every sendMessage the server received: clientMsgId and body. */
  received: { clientMsgId: string; body: string }[];
  /** Committed by the server, in seq order. */
  committed: string[];
  /** Overrides of the `/sync` row's cursors. */
  row: SyncRow;
  client(): ChatClient;
  restart(): Promise<void>;
  settle(): Promise<void>;
}

/**
 * A server that commits each clientMsgId once (a repeat gets the original Ack) and answers
 * through `decide`: `ack`, an error code to reject, or `hold` to never answer.
 */
async function setup(
  decide: (body: string, attempt: number) => string,
  featureLevel = 0,
): Promise<Setup> {
  const server = startMemoryServer({ welcome: { userId: USER, featureLevel } });
  const clock = createFakeClock();
  const storage = new MemoryStorage();
  const received: { clientMsgId: string; body: string }[] = [];
  const committed: string[] = [];
  const row: SyncRow = {};
  const attempts = new Map<string, number>();
  server.onRequest('sendMessage', (frame: ClientFrameJson) => {
    const send = frame.sendMessage ?? {};
    const clientMsgId = send.clientMsgId ?? '';
    const body = send.body ?? '';
    received.push({ clientMsgId, body });
    const attempt = (attempts.get(clientMsgId) ?? 0) + 1;
    attempts.set(clientMsgId, attempt);
    const verdict = decide(body, attempt);
    if (verdict === 'hold') return undefined;
    if (verdict !== 'ack') {
      return { error: { code: verdict as 'ERROR_CODE_RATE_LIMITED', retryAfterMs: 500 } };
    }
    let seq = committed.indexOf(clientMsgId) + 1;
    if (seq === 0) {
      committed.push(clientMsgId);
      seq = committed.length;
    }
    return {
      ack: {
        id: `0190f0a1-0000-7000-8000-${seq.toString().padStart(12, '0')}`,
        seq: seq.toString(),
        createdAt: '2026-11-29T09:00:00Z',
      },
    };
  });
  let current: ChatClient | null = null;
  // Per process: a dead process's timers stay dead after the next one starts.
  let life = { dead: false };
  const make = (): ChatClient => {
    const mine = { dead: false };
    life = mine;
    const alive = (): boolean => !mine.dead;
    return createChatClient({
      endpoints: ['ws://n1.corp.example/ws'],
      baseUrl: 'https://yanki.corp.example',
      fetch: syncFetch(committed, row),
      getToken: () => Promise.resolve('token'),
      deviceId: '5a3c9e2b-1f44-4c8a-9d21-7e6b0f1a2c33',
      userId: USER,
      client: { platform: 'web', appVersion: '0.1.0', os: 'test', locale: 'tr-TR' },
      storage,
      webSocketFactory: server.webSocketFactory,
      timers: {
        setTimeout: (handler, ms) =>
          clock.setTimeout(() => {
            if (alive()) handler();
          }, ms),
        clearTimeout: (handle) => {
          clock.clearTimeout(handle);
        },
        now: () => clock.now(),
      },
      random: seededRandom(7),
    });
  };
  const settle = async (): Promise<void> => {
    for (let i = 0; i < 8; i += 1) await flush();
  };
  const open = async (): Promise<void> => {
    const client = current;
    if (client === null) return;
    await client.start();
    for (let i = 0; i < 100 && client.ws.state !== 'open'; i += 1) {
      await clock.advanceAsync(100);
      await settle();
    }
    await clock.advanceAsync(0);
    await settle();
  };
  current = make();
  await open();
  return {
    server,
    clock,
    storage,
    received,
    committed,
    row,
    client: () => {
      if (current === null) throw new Error('no client');
      return current;
    },
    async restart() {
      // The process dies: no Bye, no further timer, the socket just goes away.
      life.dead = true;
      server.dropConnection();
      await settle();
      current = make();
      await open();
    },
    settle,
  };
}

describe('outbox', () => {
  it('keeps one send in flight per conversation, so a rejected send cannot reorder it', async () => {
    const s = await setup((body, attempt) =>
      body === 'b' && attempt === 1 ? 'ERROR_CODE_RATE_LIMITED' : 'ack',
    );
    const client = s.client();
    await client.send(C1, 'a');
    await client.send(C1, 'b');
    await client.send(C1, 'c');
    await s.settle();
    // `b` was refused; `c` waits behind it instead of overtaking it.
    expect(s.received.map((r) => r.body)).toEqual(['a', 'b']);
    await s.clock.advanceAsync(499);
    await s.settle();
    expect(s.received.map((r) => r.body)).toEqual(['a', 'b']);
    await s.clock.advanceAsync(1);
    await s.settle();
    expect(s.received.map((r) => r.body)).toEqual(['a', 'b', 'b', 'c']);
    // The retry reused the clientMsgId.
    expect(s.received[1]?.clientMsgId).toBe(s.received[2]?.clientMsgId);
    const messages = await client.listMessages(C1, { limit: 10 });
    expect(messages.map((m) => [m.seq, m.body])).toEqual([
      [1n, 'a'],
      [2n, 'b'],
      [3n, 'c'],
    ]);
    expect(await s.storage.listOutbox()).toEqual([]);
    client.stop();
  });

  it('keeps a permanently refused send as failed and goes on with the next', async () => {
    const s = await setup((body) => (body === 'x' ? 'ERROR_CODE_NOT_FOUND' : 'ack'));
    const client = s.client();
    await client.send(C1, 'x');
    await client.send(C1, 'y');
    await s.settle();
    expect(s.received.map((r) => r.body)).toEqual(['x', 'y']);
    const [failed] = await s.storage.listOutbox();
    expect(failed).toMatchObject({ body: 'x', state: 'failed', error: 'ERROR_CODE_NOT_FOUND' });
    expect((await client.listMessages(C1, { limit: 10 })).map((m) => m.body)).toEqual(['y']);
    client.stop();
  });

  it('treats an error code name it does not know as permanent, so the queue goes on', async () => {
    // On the wire a newer server's code is a name this client cannot decode (it reads as 0).
    const s = await setup((body) => (body === 'x' ? 'ERROR_CODE_FROM_THE_FUTURE' : 'ack'));
    const client = s.client();
    await client.send(C1, 'x');
    await client.send(C1, 'y');
    await s.settle();
    expect(s.received.map((r) => r.body)).toEqual(['x', 'y']);
    const [failed] = await s.storage.listOutbox();
    expect(failed).toMatchObject({ body: 'x', state: 'failed' });
    client.stop();
  });

  it('drops a refused edit from the queue and keeps a refused send (T14 rule 5, P20 be)', async () => {
    const s = await setup((body) => (body === 'x' ? 'ERROR_CODE_NOT_FOUND' : 'ack'), 3);
    s.server.onRequest('editMessage', () => ({ error: { code: 'ERROR_CODE_FORBIDDEN' } }));
    const client = s.client();
    const failures: unknown[] = [];
    client.on('operationFailed', (failure) => failures.push(failure));
    await client.send(C1, 'a');
    const refused = await client.send(C1, 'x');
    await s.settle();
    const [stored] = await client.listMessages(C1, { limit: 10 });
    const id = stored?.id ?? '';
    await client.editMessage(C1, { messageId: id }, 'a edited');
    await s.settle();
    // The edit is gone from the store and the views; the message shows its server state.
    expect(await s.storage.listOperations()).toEqual([]);
    expect(await client.messageView(C1, { messageId: id })).toMatchObject({
      displayBody: 'a',
      pending: [],
      failed: false,
    });
    // The send stays as failed, for the user to retry or discard; signing out would lose it.
    expect(await client.messageView(C1, { clientMsgId: refused })).toMatchObject({
      failed: true,
    });
    expect(failures).toEqual([
      { kind: 'send', conversationId: C1, clientMsgId: refused, code: 'ERROR_CODE_NOT_FOUND' },
      { kind: 'edit', conversationId: C1, messageId: id, code: 'ERROR_CODE_FORBIDDEN' },
    ]);
    expect(client.hasPendingOperations()).toBe(true);
    await client.discardSend(refused);
    expect(client.hasPendingOperations()).toBe(false);
    client.stop();
  });

  it('reports an operation on an own message it cannot find through operationFailed', async () => {
    const s = await setup(() => 'ack');
    const client = s.client();
    const failures: unknown[] = [];
    client.on('operationFailed', (failure) => failures.push(failure));
    const unknown = '0190f0a1-0000-7000-8000-00000000dead';
    await expect(client.editMessage(C1, { clientMsgId: unknown }, 'x')).resolves.toBeUndefined();
    expect(failures).toEqual([
      { kind: 'edit', conversationId: C1, clientMsgId: unknown, code: 'ERROR_CODE_NOT_FOUND' },
    ]);
    client.stop();
  });

  it('resumes after a crash with the same clientMsgId and stores the message once', async () => {
    let answer = false;
    const s = await setup(() => (answer ? 'ack' : 'hold'));
    await s.client().send(C1, 'durable');
    await s.settle();
    expect(s.received).toHaveLength(1);
    // The server committed nothing visible to the client yet; the process dies with the send
    // in flight.
    answer = true;
    await s.restart();
    await s.settle();
    expect(s.received.map((r) => r.body)).toEqual(['durable', 'durable']);
    expect(s.received[0]?.clientMsgId).toBe(s.received[1]?.clientMsgId);
    expect(s.committed).toHaveLength(1);
    expect((await s.client().listMessages(C1, { limit: 10 })).map((m) => m.body)).toEqual([
      'durable',
    ]);
    expect(await s.storage.listOutbox()).toEqual([]);
    s.client().stop();
  });

  it('sends a rate-limited MarkRead again only after retryAfterMs', async () => {
    const s = await setup(() => 'ack');
    const reads: string[] = [];
    s.server.onRequest('markRead', (frame: ClientFrameJson) => {
      reads.push(frame.markRead?.seq ?? '');
      return reads.length === 1
        ? { error: { code: 'ERROR_CODE_RATE_LIMITED', retryAfterMs: 5_000 } }
        : { ack: {} };
    });
    s.client().markRead(C1, 3n);
    await s.settle();
    expect(reads).toEqual(['3']);
    // The usual interval (1 s) is not enough: the server asked for 5 s.
    await s.clock.advanceAsync(4_999);
    await s.settle();
    expect(reads).toEqual(['3']);
    await s.clock.advanceAsync(1);
    await s.settle();
    expect(reads).toEqual(['3', '3']);
    s.client().stop();
  });

  it('sends the current presence set again after a refusal, unless a newer request came', async () => {
    const s = await setup(() => 'ack');
    const sets: string[][] = [];
    let refuse = 2;
    s.server.onRequest('presenceSubscribe', (frame: ClientFrameJson) => {
      sets.push(frame.presenceSubscribe?.userIds ?? []);
      if (refuse === 0) return { ack: {} };
      refuse -= 1;
      return { error: { code: 'ERROR_CODE_RATE_LIMITED', retryAfterMs: 2_000 } };
    });
    await expect(s.client().subscribePresence([PEER])).rejects.toMatchObject({
      code: ErrorCode.RATE_LIMITED,
    });
    // Two refusals in a row: each waits the time its refusal named, then sends the set again.
    await s.clock.advanceAsync(1_999);
    await s.settle();
    expect(sets).toEqual([[PEER]]);
    await s.clock.advanceAsync(1);
    await s.settle();
    expect(sets).toEqual([[PEER], [PEER]]);
    await s.clock.advanceAsync(2_000);
    await s.settle();
    expect(sets).toEqual([[PEER], [PEER], [PEER]]);
    // Accepted: nothing more goes.
    await s.clock.advanceAsync(10_000);
    await s.settle();
    expect(sets).toHaveLength(3);
    // A refused set that a newer request replaces is not sent again (the set became empty).
    refuse = 1;
    await s
      .client()
      .subscribePresence([PEER, OTHER])
      .catch(() => undefined);
    await s.client().subscribePresence([]);
    await s.clock.advanceAsync(10_000);
    await s.settle();
    expect(sets.slice(3)).toEqual([[PEER, OTHER], []]);
    s.client().stop();
  });

  it('sends the presence set again after UNAVAILABLE and after a lost answer, backing off', async () => {
    const s = await setup(() => 'ack');
    const replies = ['unavailable', 'silent', 'ack'];
    const sets: string[][] = [];
    s.server.onRequest('presenceSubscribe', (frame: ClientFrameJson) => {
      sets.push(frame.presenceSubscribe?.userIds ?? []);
      const reply = replies.shift() ?? 'ack';
      if (reply === 'silent') return undefined;
      if (reply === 'unavailable') return { error: { code: 'ERROR_CODE_UNAVAILABLE' } };
      return { ack: {} };
    });
    await expect(s.client().subscribePresence([PEER])).rejects.toMatchObject({
      code: ErrorCode.UNAVAILABLE,
    });
    // No wait named: 1 s, then the request goes unanswered until the client's reply timeout.
    await s.clock.advanceAsync(1_000);
    await s.settle();
    expect(sets).toHaveLength(2);
    await s.clock.advanceAsync(15_000);
    await s.settle();
    // The second failure in a row doubles the wait.
    await s.clock.advanceAsync(1_999);
    await s.settle();
    expect(sets).toHaveLength(2);
    await s.clock.advanceAsync(1);
    await s.settle();
    expect(sets).toEqual([[PEER], [PEER], [PEER]]);
    await s.clock.advanceAsync(60_000);
    await s.settle();
    expect(sets).toHaveLength(3);
    s.client().stop();
  });

  it('forgets presence while the connection is not open and fills it from the next snapshot', async () => {
    const s = await setup(() => 'ack');
    let refuse = false;
    s.server.onRequest('presenceSubscribe', (frame: ClientFrameJson, connection) => {
      if (refuse) {
        refuse = false;
        return { error: { code: 'ERROR_CODE_RATE_LIMITED', retryAfterMs: 1_500 } };
      }
      const ids = frame.presenceSubscribe?.userIds ?? [];
      queueMicrotask(() => {
        connection.send({
          presenceUpdate: {
            entries: ids.map((userId) => ({ userId, status: 'PRESENCE_STATUS_ONLINE' })),
          },
        });
      });
      return { ack: {} };
    });
    await s.client().subscribePresence([PEER]);
    await s.settle();
    expect(s.client().store.getState().presence.get(PEER)).toBe(true);
    // The link drops: the last value heard is no longer shown.
    refuse = true;
    s.server.dropConnection();
    await s.settle();
    expect(s.client().store.getState().connection).not.toBe('open');
    expect(s.client().store.getState().presence.size).toBe(0);
    // Back again: the re-send after Welcome is refused once and goes again after retryAfterMs.
    for (let i = 0; i < 100 && s.client().ws.state !== 'open'; i += 1) {
      await s.clock.advanceAsync(100);
      await s.settle();
    }
    await s.settle();
    expect(s.client().store.getState().presence.get(PEER)).toBeUndefined();
    await s.clock.advanceAsync(1_500);
    await s.settle();
    expect(s.client().store.getState().presence.get(PEER)).toBe(true);
    s.client().stop();
  });

  it('sends a read again when /sync shows the server behind the local cursor', async () => {
    const s = await setup(() => 'ack');
    const reads: string[] = [];
    let answer = false;
    s.server.onRequest('markRead', (frame: ClientFrameJson) => {
      const seq = frame.markRead?.seq ?? '';
      reads.push(seq);
      if (!answer) return undefined; // the process dies before the Ack
      s.row.lastReadSeq = Number(seq);
      return { ack: {} };
    });
    s.row.lastSeq = 5;
    s.row.lastReadSeq = 2;
    const synced = s.client().reconcile();
    await s.clock.advanceAsync(0);
    await s.settle();
    await synced;
    s.client().markRead(C1, 5n);
    await s.settle();
    expect(reads).toEqual(['5']);
    // The local cursor moved before the Ack; the new process holds it and the server does not.
    answer = true;
    await s.restart();
    await s.settle();
    expect(s.client().engine.conversation(C1)?.lastReadSeq).toBe(5n);
    // The first /sync of the new process shows 2 < 5: the engine sends the read again, once.
    expect(reads).toEqual(['5', '5']);
    expect(s.row.lastReadSeq).toBe(5);
    // The app reading the same end sends nothing, nor does a /sync that agrees.
    s.client().markRead(C1, 5n);
    const again = s.client().reconcile();
    await s.clock.advanceAsync(2_000);
    await s.settle();
    await again;
    expect(reads).toEqual(['5', '5']);
    s.client().stop();
  });

  // The server cannot parse a frame with half a surrogate pair and closes with 1003, for good
  // (docs/protocol.md "Kodlama"; server: FrameCodecTests).
  describe('half a surrogate pair', () => {
    const HALF = 'cut \ud83d';
    const WELL = 'cut \ufffd';

    it('is replaced in a send and an edit: one text on screen, in the store and on the wire', async () => {
      const s = await setup(() => 'ack', 3);
      const edits: string[] = [];
      s.server.onRequest('editMessage', (frame: ClientFrameJson) => {
        edits.push(frame.editMessage?.body ?? '');
        return { ack: { rev: '1' } };
      });
      const client = s.client();
      // Two in one conversation: the second waits, so its stored entry is seen (and rewritten).
      await client.send(C1, `${HALF} 1`);
      const waiting = await client.send(C1, `${HALF} \ude00\ud83d\ude00`);
      expect((await s.storage.listOutbox()).map((e) => e.body)).toContain(
        `${WELL} \ufffd\ud83d\ude00`,
      );
      await client.editMessage(C1, { clientMsgId: waiting }, HALF);
      expect(await client.messageView(C1, { clientMsgId: waiting })).toMatchObject({
        displayBody: WELL,
      });
      await s.settle();
      expect(s.received.map((r) => r.body)).toEqual([`${WELL} 1`, WELL]);
      expect(await s.storage.listOutbox()).toEqual([]);
      const messages = await client.listMessages(C1, { limit: 10 });
      expect(messages.map((m) => m.body)).toEqual([`${WELL} 1`, WELL]);

      await client.editMessage(C1, { messageId: messages[0]?.id ?? '' }, `${HALF}!`);
      await s.settle();
      expect(edits).toEqual([`${WELL}!`]);
      expect(
        (await client.messageView(C1, { messageId: messages[0]?.id ?? '' }))?.displayBody,
      ).toBe(`${WELL}!`);
      client.stop();
    });

    it('stored by an older version heals: the send and the edit go out well formed', async () => {
      const s = await setup(() => 'ack', 3);
      const edits: string[] = [];
      s.server.onRequest('editMessage', (frame: ClientFrameJson) => {
        edits.push(frame.editMessage?.body ?? '');
        return { ack: { rev: '1' } };
      });
      await s.client().send(C1, 'a');
      await s.settle();
      const [held] = await s.client().listMessages(C1, { limit: 10 });
      const stored = {
        conversationId: C1,
        createdAt: s.clock.now(),
        state: 'pending' as const,
        body: HALF,
      };
      await s.storage.write({
        putOutbox: [{ ...stored, clientMsgId: PEER, metadata: '', order: 100, transmitted: true }],
        putOperations: [
          { ...stored, opId: OTHER, kind: 'edit', order: 101, messageId: held?.id ?? '' },
        ],
      });
      await s.restart();
      await s.settle();
      expect(s.received.map((r) => r.body)).toEqual(['a', WELL]);
      expect(edits).toEqual([WELL]);
      expect(await s.storage.listOutbox()).toEqual([]);
      const views = await s.client().messageViews(C1, { limit: 10 });
      expect(views.map((v) => v.displayBody)).toEqual([WELL, WELL]);
      s.client().stop();
    });
  });
});
