import { describe, expect, it } from 'vitest';
import { createFakeClock, flush, startFakeChatServer } from '@yanki/test-utils';
import type { FakeChatServer, FakeClock } from '@yanki/test-utils';
import { createCallsClient } from '../src/calls/index.js';
import type { CallsClient } from '../src/calls/index.js';
import { createChatClient, MemoryStorage } from '../src/index.js';
import type { ChatClient, HttpFetch } from '../src/index.js';
import { RecordingPort } from './calls/stub.js';

/**
 * The calls entry against the reference server (the protocol taken literally) behind the fake chat
 * server: two devices of one person, the races of "Durum makinesi ve yarışlar", a lost hint, a
 * request whose answer is lost, and the call card's read-cursor rule (P12).
 */

interface Device {
  chat: ChatClient;
  calls: CallsClient;
  port: RecordingPort;
  /** Cut the next request whose path ends with this after the server applied it. */
  cutAfter(pathEnd: string): void;
}

interface World {
  server: FakeChatServer;
  clock: FakeClock;
  alice: string;
  bob: string;
  dm: string;
  device(userId: string, supportedFeatureLevel?: number): Promise<Device>;
  settle(): Promise<void>;
  advance(ms: number): Promise<void>;
  /** Start a ring from `userId` (the caller's own HTTP request). */
  ring(userId: string, conversationId: string): string;
}

function createWorld(): World {
  const clock = createFakeClock();
  const server = startFakeChatServer({ now: () => clock.time, seed: 7 });
  const alice = server.addUser('alice');
  const bob = server.addUser('bob');
  const created = server.httpOk(alice, 'POST', '/api/v1/conversations/dm', { userId: bob });
  const dm = (created.conversation as { id: string }).id;
  const settle = async (): Promise<void> => {
    for (let i = 0; i < 20; i += 1) await flush();
  };
  const advance = async (ms: number): Promise<void> => {
    await clock.advanceAsync(ms);
    await settle();
  };
  let devices = 0;
  const world: World = {
    server,
    clock,
    alice,
    bob,
    dm,
    settle,
    advance,
    async device(userId, supportedFeatureLevel = 5) {
      devices += 1;
      const token = server.reference.issueToken(userId);
      let cut: string | undefined;
      const fetch: HttpFetch = (url, init) => {
        const path = new URL(url).pathname;
        if (cut !== undefined && path.endsWith(cut)) {
          cut = undefined;
          return server.fetch(url, init).then(() => Promise.reject(new Error('connection lost')));
        }
        return server.fetch(url, init);
      };
      const chat = createChatClient({
        endpoints: ['ws://n1.corp.example/ws'],
        baseUrl: 'https://yanki.corp.example',
        fetch,
        getToken: () => Promise.resolve(token),
        deviceId: `5a3c9e2b-1f44-4c8a-9d21-7e6b0f1a2c${devices.toString().padStart(2, '0')}`,
        userId,
        client: { platform: 'web', appVersion: '0.1.0', os: 'test', locale: 'tr-TR' },
        storage: new MemoryStorage(),
        webSocketFactory: server.webSocketFactory,
        timers: clock,
        supportedFeatureLevel,
      });
      const calls = createCallsClient({
        chat,
        baseUrl: 'https://yanki.corp.example',
        fetch,
        getToken: () => Promise.resolve(token),
        timers: clock,
        clock: () => clock.time,
      });
      const port = new RecordingPort();
      calls.attachMedia(port);
      await chat.start();
      for (let spent = 0; chat.ws.state !== 'open'; spent += 250) {
        if (spent > 30_000) throw new Error('the device never connected');
        await advance(250);
      }
      await settle();
      return {
        chat,
        calls,
        port,
        cutAfter(pathEnd) {
          cut = pathEnd;
        },
      };
    },
    ring(userId, conversationId) {
      const answer = server.httpOk(
        userId,
        'POST',
        `/api/v1/conversations/${conversationId}/calls`,
        {
          requestId: server.reference.newId(),
          mode: 'ring',
        },
      );
      return (answer.call as { id: string }).id;
    },
  };
  return world;
}

const ringing = (d: Device, id: string): boolean =>
  d.calls.getState().ringing.some((c) => c.id === id);

describe('calls against the reference server', () => {
  it('rings on both devices of the callee; an answer on one stops the other at once', async () => {
    const w = createWorld();
    const caller = await w.device(w.alice);
    const phone = await w.device(w.bob);
    const laptop = await w.device(w.bob);
    const id = w.ring(w.alice, w.dm);
    await w.settle();
    expect(ringing(phone, id) && ringing(laptop, id)).toBe(true);
    expect(caller.calls.getState().calls[0]).toMatchObject({
      id,
      startedByMe: true,
      canCancel: true,
    });

    const answered = await laptop.calls.accept(id);
    expect(answered).toMatchObject({ ok: true, call: { state: 'active', here: true } });
    await w.settle();
    // The other device stopped with the hint (no read in between), and shows where the call is.
    expect(ringing(phone, id)).toBe(false);
    expect(phone.calls.getState().calls[0]).toMatchObject({ me: 'joined', elsewhere: true });
    expect(await phone.calls.accept(id)).toEqual({ ok: false, problem: 'answered-elsewhere' });
    expect(laptop.port.connects).toHaveLength(1);
    expect(phone.port.connects).toHaveLength(0);
    expect(caller.calls.getState().calls[0]).toMatchObject({ state: 'active', canCancel: false });
  });

  it('two devices answering in the same instant get one seat', async () => {
    const w = createWorld();
    await w.device(w.alice);
    const phone = await w.device(w.bob);
    const laptop = await w.device(w.bob);
    const id = w.ring(w.alice, w.dm);
    await w.settle();
    const results = await Promise.all([phone.calls.accept(id), laptop.calls.accept(id)]);
    await w.settle();
    expect(results.map((r) => (r.ok ? 'seat' : r.problem)).sort()).toEqual([
      'answered-elsewhere',
      'seat',
    ]);
    expect(ringing(phone, id) || ringing(laptop, id)).toBe(false);
    const seated = [phone, laptop].filter((d) => d.calls.getState().current?.call.here === true);
    expect(seated).toHaveLength(1);
  });

  it('an accept whose answer is lost is repeated with the same id and gets the same seat', async () => {
    const w = createWorld();
    await w.device(w.alice);
    const phone = await w.device(w.bob);
    const laptop = await w.device(w.bob);
    const id = w.ring(w.alice, w.dm);
    await w.settle();
    phone.cutAfter('/accept');
    const pending = phone.calls.accept(id);
    for (let i = 0; i < 8; i += 1) await w.advance(250);
    expect(await pending).toMatchObject({ ok: true, call: { here: true } });
    // The server gave the same seat twice (two pairs), and the device was not told it moved.
    expect(w.server.reference.calls.pairs.filter((p) => p.userId === w.bob)).toHaveLength(2);
    await w.settle();
    expect(phone.calls.getState().current?.out).toBeUndefined();
    expect(laptop.calls.getState().calls[0]).toMatchObject({ elsewhere: true });
  });

  it('a lost hint that ended the ring: the next connection reads the truth', async () => {
    const w = createWorld();
    const caller = await w.device(w.alice);
    const callee = await w.device(w.bob);
    const id = w.ring(w.alice, w.dm);
    await w.settle();
    expect(ringing(callee, id)).toBe(true);
    w.server.chaos = { loss: 1 };
    expect(await caller.calls.cancel(id)).toMatchObject({ ok: true, call: { state: 'ended' } });
    await w.settle();
    expect(ringing(callee, id)).toBe(true); // nothing told it
    // It answers: the call ended meanwhile; the ring stops and the call is read.
    expect(await callee.calls.accept(id)).toEqual({ ok: false, problem: 'ended' });
    await w.settle();
    expect(ringing(callee, id)).toBe(false);
    expect(callee.calls.getState().calls).toEqual([]);
  });

  it('a reconnect in the middle of a ring gets it back; without one the ring ends at the server’s time', async () => {
    const w = createWorld();
    await w.device(w.alice);
    const callee = await w.device(w.bob);
    const id = w.ring(w.alice, w.dm);
    await w.settle();
    w.server.chaos = { loss: 1 }; // nothing live arrives any more
    await w.advance(10_000);
    w.server.dropClients();
    w.server.chaos = {};
    for (let i = 0; i < 20 && callee.chat.ws.state !== 'open'; i += 1) await w.advance(500);
    expect(callee.chat.ws.state).toBe('open');
    expect(ringing(callee, id)).toBe(true);
    // The server's own deadline (the reference server's clock is the virtual one).
    const list = w.server.httpOk(w.bob, 'GET', '/api/v1/calls');
    const deadline = Date.parse(
      String((list.calls as { ringDeadline: string }[])[0]?.ringDeadline),
    );
    const left = deadline - w.clock.time;
    expect(left).toBeGreaterThan(0);
    await w.advance(left - 1);
    expect(ringing(callee, id)).toBe(true);
    await w.advance(1);
    expect(ringing(callee, id)).toBe(false);
  });

  it('a leave on a ring past its deadline finds the row missed and changes nothing', async () => {
    const w = createWorld();
    const id = w.ring(w.alice, w.dm);
    await w.advance(31_000); // no deadline job ran: the leave itself meets the deadline first
    const answer = w.server.httpOk(w.bob, 'POST', `/api/v1/calls/${id}/leave`);
    expect(answer.call).toMatchObject({
      state: 'CALL_STATE_ENDED',
      outcome: 'CALL_OUTCOME_MISSED',
      seat: { state: 'CALL_PARTICIPANT_STATE_MISSED' },
    });
  });

  it('the starter’s own call card moves no read cursor from level 5 (P12); level 4 keeps the old rule', async () => {
    for (const level of [5, 4]) {
      const w = createWorld();
      const caller = await w.device(w.alice, level);
      const callee = await w.device(w.bob, level);
      w.server.httpOk(w.alice, 'POST', `/api/v1/conversations/${w.dm}/calls`, {
        requestId: w.server.reference.newId(),
        mode: 'ring',
      });
      await w.settle();
      if (level === 5) {
        const id = callee.calls.getState().ringing[0]?.id ?? '';
        expect(await callee.calls.decline(id)).toMatchObject({ ok: true });
      } else {
        // The one gate: a client whose effective level is 4 has no calls, whatever the node says.
        expect(callee.calls.getState()).toMatchObject({ available: false, ringing: [] });
        const list = w.server.httpOk(w.bob, 'GET', '/api/v1/calls');
        const id = (list.calls as { id: string }[])[0]?.id ?? '';
        w.server.httpOk(w.bob, 'POST', `/api/v1/calls/${id}/decline`);
      }
      await w.settle();
      const mine = caller.chat.engine.conversation(w.dm);
      const theirs = callee.chat.engine.conversation(w.dm);
      expect(mine?.lastSeq).toBe(1n);
      expect(mine?.lastReadSeq).toBe(level === 5 ? 0n : 1n);
      // The callee sees the card as an unread message either way.
      expect(theirs?.lastReadSeq).toBe(0n);
      const row = caller.chat.store.getState().conversations.find((c) => c.id === w.dm);
      expect(Number(row?.unread ?? 0)).toBe(0);
    }
  });
});
