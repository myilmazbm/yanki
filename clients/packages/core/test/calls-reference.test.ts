import { describe, expect, it } from 'vitest';
import { CallKind, CallOutcome, MessageKind } from '@yanki/protocol/v1';
import { createFakeClock, flush, startFakeChatServer } from '@yanki/test-utils';
import type { FakeChatServer, FakeClock } from '@yanki/test-utils';
import { createCallsClient } from '../src/calls/index.js';
import type { CallsClient } from '../src/calls/index.js';
import {
  CLIENT_FEATURE_LEVEL,
  createChatApi,
  createChatClient,
  MemoryStorage,
} from '../src/index.js';
import type { ChatClient, HttpFetch, StoredCallCard } from '../src/index.js';
import { RecordingPort } from './calls/stub.js';

/**
 * The calls entry against the reference server (the protocol taken literally) behind the fake chat
 * server: two devices of one person, the races of "Durum makinesi ve yarışlar", a lost hint, a
 * request whose answer is lost, a decline or leave around the ring's deadline (P17), the call
 * card on its way into the store, and the card's read-cursor rule (P12).
 */

interface Device {
  chat: ChatClient;
  calls: CallsClient;
  port: RecordingPort;
  /** The path of every request this device sent. */
  paths: string[];
  /** Cut the next request whose path ends with this after the server applied it. */
  cutAfter(pathEnd: string): void;
  /**
   * The mesh's link repair (protocol "Arama ipucu", server rule (ii)): this device's own hint of
   * `callId`, the last it got, sent again at `version` (the call's version now).
   */
  repair(callId: string, version: string): void;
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
      const paths: string[] = [];
      /** The device's sockets, and the call hints delivered to them (as sent). */
      const sockets: { deliver(text: string): void }[] = [];
      const hints: string[] = [];
      const fetch: HttpFetch = (url, init) => {
        const path = new URL(url).pathname;
        paths.push(path);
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
        webSocketFactory: (url) => {
          const socket = server.webSocketFactory(url) as ReturnType<
            typeof server.webSocketFactory
          > & { deliver(text: string): void };
          const deliver = socket.deliver.bind(socket);
          socket.deliver = (text) => {
            if (text.includes('"callHint"')) hints.push(text);
            deliver(text);
          };
          sockets.push(socket);
          return socket;
        },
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
        paths,
        cutAfter(pathEnd) {
          cut = pathEnd;
        },
        repair(callId, version) {
          const last = [...hints].reverse().find((text: string) => {
            const hint = (JSON.parse(text) as { callHint?: { callId?: string; ownState?: string } })
              .callHint;
            return hint?.callId === callId && hint.ownState !== undefined;
          });
          if (last === undefined) throw new Error('no own hint to repair');
          const frame = JSON.parse(last) as { id?: string; callHint: { version: string } };
          delete frame.id;
          frame.callHint.version = version;
          sockets.at(-1)?.deliver(JSON.stringify(frame));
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

  it('a meeting where people come and go, a co-host is made and unmade, and the mesh repairs: no device reads the call (P50)', async () => {
    const w = createWorld();
    const others = ['carol', 'dave', 'erin'].map((name) => w.server.addUser(name));
    const group = w.server.createGroup(w.alice, [w.bob, ...others]);
    const host = await w.device(w.alice);
    const bob = await w.device(w.bob);
    const carol = await w.device(others[0] ?? '');
    const started = await host.calls.start(group, 'meeting');
    const id = started.ok ? started.call.id : '';
    expect((await bob.calls.join(id)).ok).toBe(true);
    expect((await carol.calls.join(id)).ok).toBe(true);
    await w.advance(1_000);
    const devices = [host, bob, carol];
    const readsOf = (d: Device): number =>
      d.paths.filter((p) => p === `/api/v1/calls/${id}`).length;
    const joinAs = (user: string): void => {
      w.server.httpOk(user, 'POST', `/api/v1/calls/${id}/join`, {
        requestId: w.server.reference.newId(),
      });
    };
    for (let round = 0; round < 2; round += 1)
      for (const user of others.slice(1)) {
        joinAs(user);
        await w.settle();
        await w.advance(500);
        w.server.httpOk(user, 'POST', `/api/v1/calls/${id}/leave`);
        await w.settle();
        await w.advance(500);
      }
    // Bob is made co-host and unmade: his own hints at newer versions, nothing new in them.
    for (const cohost of [true, false]) {
      w.server.httpOk(w.alice, 'PUT', `/api/v1/calls/${id}/participants/${w.bob}/cohost`, {
        cohost,
      });
      await w.settle();
      await w.advance(1_000);
    }
    // A mesh link comes back: every seated person's own hint again, at the call's version now
    // (newer than any of them holds, since others came and went).
    const version = (
      w.server.httpOk(w.alice, 'GET', `/api/v1/calls/${id}`).call as {
        version: string;
      }
    ).version;
    for (const d of devices) d.repair(id, version);
    await w.settle();
    await w.advance(60_000);
    expect(devices.map(readsOf)).toEqual([0, 0, 0]);
    expect(devices.map((d) => d.calls.getState().current?.call.id)).toEqual([id, id, id]);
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

  it('a decline or a leave one tick before, at and after the deadline (P17), with the deadline job run first or not', async () => {
    const declined = {
      state: 'CALL_STATE_ENDED',
      outcome: 'CALL_OUTCOME_DECLINED',
      seat: { state: 'CALL_PARTICIPANT_STATE_DECLINED' },
    };
    const missed = {
      state: 'CALL_STATE_ENDED',
      outcome: 'CALL_OUTCOME_MISSED',
      seat: { state: 'CALL_PARTICIPANT_STATE_MISSED' },
    };
    const cases = [
      { tick: -1, job: false, expected: declined },
      { tick: 0, job: false, expected: missed },
      { tick: 1, job: false, expected: missed },
      { tick: 0, job: true, expected: missed },
      { tick: 1, job: true, expected: missed },
    ];
    for (const action of ['decline', 'leave'])
      for (const { tick, job, expected } of cases) {
        const what = `${action} at deadline${tick >= 0 ? '+' : ''}${tick.toString()} ms, job ${String(job)}`;
        const w = createWorld();
        const id = w.ring(w.alice, w.dm);
        const read = w.server.httpOk(w.bob, 'GET', `/api/v1/calls/${id}`);
        const deadline = Date.parse((read.call as { ringDeadline: string }).ringDeadline);
        await w.clock.advanceAsync(deadline + tick - w.clock.time);
        if (job) w.server.reference.calls.ringExpire(id);
        const before = (
          w.server.httpOk(w.bob, 'GET', `/api/v1/calls/${id}`).call as Record<string, unknown>
        ).version;
        const answer = w.server.httpOk(w.bob, 'POST', `/api/v1/calls/${id}/${action}`);
        expect(answer.call, what).toMatchObject(expected);
        const version = (answer.call as Record<string, unknown>).version;
        // One transition when the job has not run: the decline before the deadline, or the
        // deadline itself applied by the request (the request then changes nothing); none after the job.
        if (tick < 0 || !job)
          expect(BigInt(String(version)), what).toBe(BigInt(String(before)) + 1n);
        else expect(version, what).toBe(before);
        // One card, with the outcome the protocol gives.
        const page = w.server.httpOk(w.bob, 'GET', `/api/v1/conversations/${w.dm}/messages`);
        const cards = (page.messages as { call?: { outcome: string } }[]).map(
          (m) => m.call?.outcome,
        );
        expect(cards, what).toEqual([expected.outcome]);
      }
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
        await w.settle();
        // The rule holds with the card's content in the store (it arrived as a frame).
        for (const device of [caller, callee]) {
          const [card] = await device.chat.listMessages(w.dm, { limit: 10 });
          expect(card).toMatchObject({
            kind: MessageKind.CALL,
            senderId: w.alice,
            call: { callId: id, kind: CallKind.DIRECT, outcome: CallOutcome.DECLINED },
          });
        }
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

  it('a level-5 client against a level-4 node: effective level 4, no call or meeting request, nothing rings', async () => {
    // "Düzey 5 (T16)": the client calls an M5 endpoint only after a Welcome with featureLevel >= 5.
    // The reference server at 4 announces no `callsEnabled` either, so `available: false` and the
    // refused start would hold without the level gate: the effective level is what pins it here.
    // Push and device requests are the web's (`webPush`), pinned at level 4 by web-push.test.ts.
    expect(CLIENT_FEATURE_LEVEL).toBe(5);
    const w = createWorld();
    w.server.setFeatureLevel(4);
    const caller = await w.device(w.alice, CLIENT_FEATURE_LEVEL);
    const callee = await w.device(w.bob, CLIENT_FEATURE_LEVEL);
    await w.advance(5_000);
    for (const device of [caller, callee]) {
      expect(device.chat.store.getState()).toMatchObject({
        featureLevel: 4,
        featureLevelKnown: true,
      });
      expect(device.calls.getState()).toMatchObject({ available: false, calls: [], ringing: [] });
      expect(await device.calls.start(w.dm, 'ring')).toEqual({ ok: false, problem: 'unavailable' });
    }
    await w.advance(5_000);
    const m5 = /^\/api\/v1\/(calls|meetings)(\/|$)|\/calls$/;
    expect([...caller.paths, ...callee.paths].filter((path) => m5.test(path))).toEqual([]);
  });

  it('the card reaches the store from a frame and from every HTTP read; a deleted card keeps its kind and loses its content', async () => {
    const w = createWorld();
    const caller = await w.device(w.alice);
    const callee = await w.device(w.bob);
    const startedAt = w.clock.time;
    const id = w.ring(w.alice, w.dm);
    await w.settle();
    expect(await callee.calls.accept(id)).toMatchObject({ ok: true });
    await w.advance(12_400);
    expect(await caller.calls.leave(id)).toMatchObject({ ok: true });
    await w.settle();
    const expected: StoredCallCard = {
      callId: id,
      kind: CallKind.DIRECT,
      outcome: CallOutcome.COMPLETED,
      startedAt,
      durationSeconds: 12,
    };

    // The live frame, on both sides.
    const [live] = await caller.chat.listMessages(w.dm, { limit: 10 });
    expect(live?.call).toEqual(expected);
    expect((await callee.chat.listMessages(w.dm, { limit: 10 }))[0]?.call).toEqual(expected);
    const cardId = live?.id ?? '';

    // History, read through the engine by a device that was not there.
    const late = await w.device(w.bob);
    for (let i = 0; i < 20 && late.chat.engine.conversation(w.dm) === undefined; i += 1)
      await w.advance(250);
    await late.chat.loadOlder(w.dm);
    expect((await late.chat.listMessages(w.dm, { limit: 10 }))[0]?.call).toEqual(expected);

    // Each HTTP read that returns messages: history, the card as a thread's root, changes.
    const api = createChatApi({
      baseUrl: 'https://yanki.corp.example',
      fetch: w.server.fetch,
      getToken: () => Promise.resolve(w.server.reference.issueToken(w.bob)),
    });
    expect((await api.history(w.dm)).messages[0]?.call).toEqual(expected);
    await callee.chat.send(w.dm, 'about the call', '', { parentId: cardId });
    await callee.chat.addReaction(w.dm, { messageId: cardId }, '👍');
    await w.settle();
    expect((await api.thread(w.dm, cardId)).root?.call).toEqual(expected);
    const changed = (await api.changes(w.dm, 0n)).changes.find((m) => m.id === cardId);
    expect(changed).toMatchObject({ rev: 1n, call: expected });
    expect((await caller.chat.listMessages(w.dm, { limit: 10 }))[0]).toMatchObject({
      rev: 1n,
      call: expected,
    });

    // A delete empties the card; the kind stays ("Mesaj işlemleri"), on every path.
    await caller.chat.deleteMessage(w.dm, cardId);
    await w.settle();
    for (const message of [
      (await caller.chat.listMessages(w.dm, { limit: 10 }))[0],
      (await callee.chat.listMessages(w.dm, { limit: 10 }))[0],
      (await api.changes(w.dm, 1n)).changes.find((m) => m.id === cardId),
    ]) {
      expect(message).toMatchObject({ id: cardId, kind: MessageKind.CALL });
      expect(message?.deletedAt).toBeDefined();
      expect(message && 'call' in message).toBe(false);
    }
  });
});

describe('a connection gone while the seat stays (P40 a): a new pair, whatever its address', () => {
  const locates = (d: Device): number => d.paths.filter((p) => p.endsWith('/locate')).length;
  /** Time passes in small steps (a question asked after an answer is armed between them). */
  const step = async (w: World, ms: number): Promise<void> => {
    for (let spent = 0; spent < ms; spent += 250) await w.advance(250);
  };

  /** Alice rings Bob, Bob answers on `callee`: one pair, on the call's media node. */
  async function answered(w: World): Promise<{ callee: Device; id: string; url: string }> {
    await w.device(w.alice);
    const callee = await w.device(w.bob);
    const id = w.ring(w.alice, w.dm);
    await w.settle();
    expect(await callee.calls.accept(id)).toMatchObject({ ok: true });
    await w.settle();
    expect(callee.port.connects).toHaveLength(1);
    return { callee, id, url: callee.port.connects[0] ?? '' };
  }

  // What the wrapper saw differs; the entry sees `gone` each time, and the server the same node.
  it.each([
    ['the room was made again on the same node after a quick restart (P29)', 30_000],
    ['a join refused while the node is healthy', 40],
    ['a join that timed out while the node is healthy', 15_000],
  ])('%s', async (_case, after) => {
    const w = createWorld();
    const { callee, url } = await answered(w);
    await w.advance(after);
    callee.calls.mediaSignal('gone');
    await w.settle();
    expect(callee.port.connects).toEqual([url, url]);
    expect(callee.calls.getState().current).toMatchObject({ locating: false });
    expect(callee.calls.getState().current?.out).toBeUndefined();
    await step(w, 60_000);
    expect(locates(callee)).toBe(1);
  });

  it('the library gave up after its own attempts: the questions that waited become a new pair', async () => {
    const w = createWorld();
    const { callee, url } = await answered(w);
    callee.calls.mediaSignal('lost');
    await step(w, 20_000);
    // The same place each time: waited on (the library was still trying).
    expect(callee.port.connects).toHaveLength(1);
    const asked = locates(callee);
    expect(asked).toBeGreaterThan(1);
    callee.calls.mediaSignal('gone'); // ~86 s in the study; here sooner
    await step(w, 1_000);
    expect(callee.port.connects).toEqual([url, url]);
    await step(w, 60_000);
    expect(locates(callee)).toBe(asked + 1);
  });

  it('a webinar co-host demoted (P28): back as a viewer on the same node, through two seconds of refused tokens', async () => {
    const w = createWorld();
    const host = await w.device(w.alice);
    const viewer = await w.device(w.bob);
    // A port whose joins the node refuses until `until` (the revocation's two seconds).
    let until = 0;
    viewer.port.connect = function (media) {
      this.connects.push(media.url);
      if (w.clock.time < until)
        w.clock.setTimeout(() => {
          viewer.calls.mediaSignal('gone');
        }, 20);
    };
    const started = await host.calls.start(w.dm, 'meeting', { webinar: true });
    expect(started).toMatchObject({ ok: true, call: { kind: 'meeting', webinar: true } });
    const id = started.ok ? started.call.id : '';
    expect(await viewer.calls.join(id)).toMatchObject({ ok: true, call: { role: 'viewer' } });
    const cohost = (on: boolean): void => {
      w.server.httpOk(w.alice, 'PUT', `/api/v1/calls/${id}/participants/${w.bob}/cohost`, {
        cohost: on,
      });
    };
    cohost(true);
    await viewer.calls.read(id); // a hint does not carry the person's role; a read does
    expect(viewer.calls.getState().current?.call.role).toBe('cohost');
    const url = viewer.port.connects[0] ?? '';

    cohost(false);
    until = w.clock.time + 2_000;
    viewer.calls.mediaSignal('gone'); // dropped from the room with the revocation
    await w.settle();
    expect(viewer.calls.getState().current?.call.role).toBe('viewer');
    expect(viewer.port.connects).toEqual([url, url]); // refused
    await step(w, 1_000);
    expect(viewer.port.connects).toHaveLength(3); // asked again a second later: refused
    await step(w, 1_000);
    expect(viewer.port.connects).toHaveLength(4); // taken
    expect(viewer.calls.getState().current).toMatchObject({ locating: false });
    await step(w, 60_000);
    expect(locates(viewer)).toBe(3);
    expect(viewer.calls.getState().current?.out).toBeUndefined();
  });

  it('two reports in a row: one question, one pair', async () => {
    const w = createWorld();
    const { callee } = await answered(w);
    callee.calls.mediaSignal('gone');
    callee.calls.mediaSignal('gone');
    await w.settle();
    expect(locates(callee)).toBe(1);
    expect(callee.port.connects).toHaveLength(2);
  });

  it('no healthy media node (503) is not the end: asked again, with backoff, until a node is back', async () => {
    const w = createWorld();
    const { callee } = await answered(w);
    for (const node of ['media-1', 'media-2']) w.server.reference.calls.setNodeHealthy(node, false);
    callee.calls.mediaSignal('gone');
    // At 0 s, then after 3, 6, 12 and 24 s, each ±20 %: the fifth by 54 s, the sixth not before 60.
    await step(w, 55_000);
    expect(locates(callee)).toBe(5);
    expect(callee.port.connects).toHaveLength(1);
    expect(callee.calls.getState().current).toMatchObject({ locating: true });
    expect(callee.calls.getState().current?.out).toBeUndefined();
    w.server.reference.calls.setNodeHealthy('media-2', true);
    await step(w, 36_000);
    expect(callee.port.connects.at(-1)).toContain('/media-2/');
    expect(callee.calls.getState().current).toMatchObject({ locating: false });
  });

  it('the call ended meanwhile (its hint lost): no pair, the device is out, nothing more is asked', async () => {
    const w = createWorld();
    const { callee, id } = await answered(w);
    w.server.chaos = { loss: 1 };
    w.server.httpOk(w.alice, 'POST', `/api/v1/calls/${id}/end`);
    callee.calls.mediaSignal('gone');
    await w.settle();
    expect(callee.calls.getState().current?.out).toBe('ended');
    expect(callee.port.connects).toHaveLength(1);
    expect(callee.port.disconnects).toBe(1);
    await step(w, 60_000);
    expect(locates(callee)).toBe(1);
  });

  it('the seat moved to another device meanwhile (its hint lost): no pair, continued elsewhere', async () => {
    const w = createWorld();
    const { callee, id } = await answered(w);
    const laptop = await w.device(w.bob);
    w.server.chaos = { loss: 1 };
    expect(await laptop.calls.join(id)).toMatchObject({ ok: true });
    callee.calls.mediaSignal('gone');
    await w.settle();
    expect(callee.calls.getState().current?.out).toBe('elsewhere');
    expect(callee.port.connects).toHaveLength(1);
    await step(w, 60_000);
    expect(locates(callee)).toBe(1);
  });

  it("a new call answered while the previous one's note is up: one pair, on the new window's port", async () => {
    const w = createWorld();
    const { callee, id } = await answered(w);
    w.server.httpOk(w.alice, 'POST', `/api/v1/calls/${id}/end`);
    await w.settle();
    expect(callee.calls.getState().current?.out).toBe('ended'); // the old window shows why
    const next = w.ring(w.alice, w.dm);
    await w.settle();
    expect(await callee.calls.accept(next)).toMatchObject({ ok: true });
    await w.settle();
    expect(callee.port.connects).toHaveLength(1); // the old window's session got nothing
    const second = new RecordingPort();
    callee.calls.attachMedia(second);
    await w.settle();
    expect(second.connects).toHaveLength(1);
    expect(locates(callee)).toBe(0);
  });

  it('a port attached after the pair went to another port gets a fresh pair (a window mounted again)', async () => {
    const w = createWorld();
    const { callee, url } = await answered(w);
    const second = new RecordingPort();
    callee.calls.attachMedia(second);
    await w.settle();
    expect(second.connects).toEqual([url]);
    expect(locates(callee)).toBe(1);
  });
});
