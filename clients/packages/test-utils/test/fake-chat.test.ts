import { describe, expect, it } from 'vitest';
import { allowedMyReaction, FakeChatRefusal, flush, startFakeChatServer } from '../src/index.js';
import type { FakeChatChaos, FakeChatServer } from '../src/index.js';

/**
 * The fake chat server's M3 additions that a client test relies on without seeing them: a seed
 * reproduces a chaotic run exactly, hints follow their class when the outbound queue overflows,
 * a reply can come after its own live frames, a replay that overflows shows its resync before
 * `ReplayComplete`, a whole-queue overflow drops queued replies and may end a replay without
 * `ReplayComplete`, a node below feature level 3 behaves as an M2 node, an unknown error code
 * reaches the client, a write whose event would not fit one frame is refused without spending a
 * rev, "my reaction" is judged by the rule, not by equality, and a `/sync` row gives no
 * `lastEveryoneSeq` below the member's `visibleFromSeq`.
 */

type Json = Record<string, unknown>;

interface RawClient {
  inbox: Json[];
  closed: () => number | undefined;
  send(frame: Json): void;
}

/** A bare protocol client on the fake's sockets (what the chaos is applied to). */
async function connect(
  server: FakeChatServer,
  userId: string,
  hello: Json = {},
): Promise<RawClient> {
  const socket = server.webSocketFactory('ws://n1.corp.example/ws');
  const inbox: Json[] = [];
  let closeCode: number | undefined;
  socket.onmessage = (event) => {
    if (typeof event.data === 'string') inbox.push(JSON.parse(event.data) as Json);
  };
  socket.onclose = (event) => {
    closeCode = event.code;
  };
  await flush();
  socket.send(
    JSON.stringify({
      rid: 'hello',
      hello: { protoVersion: 1, token: server.token(userId), ...hello },
    }),
  );
  await flush();
  return {
    inbox,
    closed: () => closeCode,
    send(frame) {
      socket.send(JSON.stringify(frame));
    },
  };
}

const bodies = (inbox: Json[]): string[] =>
  inbox.map((frame) => Object.keys(frame).find((key) => key !== 'id') ?? 'empty');

async function chaoticRun(
  seed: number,
  chaos: FakeChatChaos,
): Promise<{ inbox: Json[]; trace: string }> {
  // The clock stands still, so the management and reaction buckets never refill: lift them.
  const limits = { userManageBurst: 1_000, userReactionBurst: 1_000 };
  const server = startFakeChatServer({ seed, chaos, trace: true, limits });
  const alice = server.addUser('alice');
  const bob = server.addUser('bob');
  const { teamId, generalId } = server.createTeam(bob, 'Ekip', [alice]);
  const client = await connect(server, alice);
  const bobActor = server.actor(bob);
  const aliceDevice = server.actor(alice);
  for (let i = 0; i < 25; i += 1) {
    const { id } = bobActor.send(generalId, `m${i.toString()}`, { mentions: [alice] });
    aliceDevice.react(generalId, id, '👍');
    client.send({
      rid: `r${i.toString()}`,
      addReaction: { conversationId: generalId, messageId: id, emoji: '🎉' },
    });
    if (i % 5 === 0) bobActor.edit(generalId, id, `m${i.toString()} (edited)`);
    server.httpOk(bob, 'PATCH', `/api/v1/channels/${generalId}`, { topic: `t${i.toString()}` });
    server.httpOk(bob, 'PATCH', `/api/v1/teams/${teamId}`, { name: `Ekip ${i.toString()}` });
    await flush();
  }
  server.releaseHeld();
  await flush();
  return { inbox: client.inbox, trace: JSON.stringify(server.events) };
}

describe('fake chat server (M3)', () => {
  it('reproduces a chaotic run exactly from its seed, hints and unknown frames included', async () => {
    const chaos: FakeChatChaos = {
      loss: 0.15,
      duplicate: 0.15,
      reorder: 0.25,
      overflow: 0.1,
      unknownFrames: 0.15,
      ackLate: 0.3,
      liveThread: 0.5,
    };
    const first = await chaoticRun(42, chaos);
    const second = await chaoticRun(42, chaos);
    expect(second).toEqual(first);
    const seen = new Set(bodies(first.inbox));
    for (const body of [
      'messageAppended',
      'messageChanged',
      'ownReactionsUpdated',
      'conversationUpdated',
      'teamUpdated',
      'resyncRequired',
      'futureHint',
    ])
      expect(seen).toContain(body);
    const liveWithThread = first.inbox.filter((frame) => {
      const event = (frame.messageAppended ?? frame.messageChanged) as Json | undefined;
      return (
        event?.path === undefined && (event?.message as Json | undefined)?.thread !== undefined
      );
    });
    expect(liveWithThread.length).toBeGreaterThan(0);
    expect(first.trace).toContain('late-reply');
    expect((await chaoticRun(43, chaos)).trace).not.toBe(first.trace);
  });

  it('overflows a durable hint into ResyncRequired and an ephemeral one into nothing', async () => {
    const server = startFakeChatServer({ chaos: { overflow: 1 } });
    const alice = server.addUser('alice');
    const bob = server.addUser('bob');
    const { teamId, generalId } = server.createTeam(bob, 'Ekip', [alice]);
    const client = await connect(server, alice);
    const before = client.inbox.length;
    server.httpOk(bob, 'PATCH', `/api/v1/teams/${teamId}`, { name: 'Yeni ad' });
    await flush();
    expect(client.inbox.length).toBe(before);
    server.httpOk(bob, 'PATCH', `/api/v1/channels/${generalId}`, { topic: 'Konu' });
    await flush();
    // The queue held C frames ({[C]}) or none (emptied, {full: true}): a seeded share of each.
    const after = client.inbox.slice(before);
    expect(after).toHaveLength(1);
    expect([{ conversationIds: [generalId] }, { full: true }]).toContainEqual(
      after[0]?.resyncRequired,
    );
  });

  it('can deliver a reply after the live frames of its own request', async () => {
    const server = startFakeChatServer({ chaos: { ackLate: 1 } });
    const alice = server.addUser('alice');
    const bob = server.addUser('bob');
    const group = server.createGroup(bob, [alice]);
    const { id } = server.actor(bob).send(group, 'bir');
    const client = await connect(server, alice);
    client.send({ rid: 'r1', addReaction: { conversationId: group, messageId: id, emoji: '👍' } });
    await flush();
    const order = bodies(client.inbox);
    expect(order.indexOf('ack')).toBeGreaterThan(order.indexOf('messageChanged'));
    expect(order.filter((body) => body === 'ack')).toHaveLength(1);
  });

  it('overflows a replay into ResyncRequired{C} ahead of ReplayComplete and drops the rest of C', async () => {
    // Every frame overflows; 0.5 is above the one-in-five share of a whole-queue overflow.
    const server = startFakeChatServer({ chaos: { overflow: 1 }, random: () => 0.5 });
    const alice = server.addUser('alice');
    const bob = server.addUser('bob');
    const group = server.createGroup(bob, [alice]);
    const actor = server.actor(bob);
    for (const body of ['bir', 'iki', 'uc']) actor.send(group, body);
    const client = await connect(server, alice, { since: { [group]: '0' } });
    const order = bodies(client.inbox);
    expect(order).not.toContain('messageAppended');
    const resync = client.inbox.find((frame) => frame.resyncRequired !== undefined);
    expect(resync?.resyncRequired).toEqual({ conversationIds: [group] });
    expect(order.indexOf('resyncRequired')).toBeLessThan(order.indexOf('replayComplete'));
    expect(client.inbox.find((frame) => frame.replayComplete !== undefined)).toMatchObject({
      replayComplete: { cursors: [{ conversationId: group, throughSeq: '3' }] },
    });
  });

  it('drops queued replies when the whole queue overflows, never sending them again', async () => {
    // 0.1: every reply is held, every live frame overflows, and the overflow empties the queue.
    const server = startFakeChatServer({ chaos: { ackLate: 1, overflow: 1 }, random: () => 0.1 });
    const alice = server.addUser('alice');
    const bob = server.addUser('bob');
    const group = server.createGroup(bob, [alice]);
    const { id } = server.actor(bob).send(group, 'bir');
    const client = await connect(server, alice);
    client.send({ rid: 'r1', addReaction: { conversationId: group, messageId: id, emoji: '👍' } });
    await flush();
    server.releaseHeld();
    await flush();
    expect(client.inbox.some((frame) => frame.ack !== undefined)).toBe(false);
    expect(client.inbox.map((frame) => frame.resyncRequired)).toContainEqual({ full: true });
    // The reaction itself was applied: a retry finds it (rev unchanged).
    expect(server.truth(alice).messages.get(group)?.[0]?.reactions).toEqual([
      { emoji: '👍', count: 1, userIds: [alice] },
    ]);
  });

  it.each([
    ['with the cursors finished before it', 0.9, true],
    ['not at all', 0.1, false],
  ])(
    'after a whole-queue overflow during a replay, sends ReplayComplete %s',
    async (_outcome, completeDraw, completes) => {
      // Draws: the first replay frame overflows (0) and empties the queue (0.1); then whether
      // ReplayComplete was queued before the overflow (dropped) or after it.
      const draws = [0, 0.1, completeDraw];
      const server = startFakeChatServer({
        chaos: { overflow: 1 },
        random: () => draws.shift() ?? 0.99,
      });
      const alice = server.addUser('alice');
      const bob = server.addUser('bob');
      const upToDate = server.createGroup(bob, [alice]);
      const behind = server.createGroup(bob, [alice]);
      const actor = server.actor(bob);
      actor.send(upToDate, 'bir');
      for (const body of ['bir', 'iki', 'uc']) actor.send(behind, body);
      const client = await connect(server, alice, { since: { [upToDate]: '1', [behind]: '0' } });
      const order = bodies(client.inbox);
      expect(order).not.toContain('messageAppended');
      expect(client.inbox.map((frame) => frame.resyncRequired)).toContainEqual({ full: true });
      const complete = client.inbox.filter((frame) => frame.replayComplete !== undefined);
      if (completes) {
        expect(complete).toEqual([
          {
            id: expect.any(String),
            replayComplete: { cursors: [{ conversationId: upToDate, throughSeq: '1' }] },
          },
        ]);
        expect(order.indexOf('resyncRequired')).toBeLessThan(order.indexOf('replayComplete'));
      } else {
        expect(complete).toEqual([]);
      }
    },
  );

  it('behaves as an M2 node below feature level 3 and as M3 again after the upgrade', async () => {
    const server = startFakeChatServer();
    const alice = server.addUser('alice');
    const bob = server.addUser('bob');
    const group = server.createGroup(bob, [alice]);
    const root = server.actor(bob).send(group, 'kok');
    const old = await connect(server, alice);
    server.setFeatureLevel(0);
    await flush();
    expect(old.closed()).toBe(1006);

    const client = await connect(server, alice);
    const welcome = client.inbox[0]?.welcome as Json;
    expect(welcome.featureLevel).toBeUndefined();
    expect(welcome.limits).not.toHaveProperty('maxMentionsPerMessage');
    client.send({
      rid: 'e1',
      editMessage: { conversationId: group, messageId: root.id, body: 'x' },
    });
    client.send({
      rid: 's1',
      sendMessage: {
        conversationId: group,
        clientMsgId: '0190f0a1-0000-7000-8000-000000000a01',
        body: 'yanit',
        parentId: root.id,
        mentions: { userIds: [bob] },
      },
    });
    await flush();
    expect(client.inbox).toContainEqual({
      id: expect.any(String),
      error: { rid: 'e1', code: 'ERROR_CODE_INVALID_FRAME', message: 'Unknown frame body.' },
    });
    expect(client.closed()).toBeUndefined();
    expect(server.httpAs(alice, 'GET', '/api/v1/teams').status).toBe(404);
    const page = server.httpAs(alice, 'GET', `/api/v1/conversations/${group}/messages`)
      .json as Json;
    expect(page).not.toHaveProperty('myReactions');

    server.setFeatureLevel(3);
    const messages = server.truth(alice).messages.get(group) ?? [];
    // The M2 node wrote the reply as a root without mentions; roots carry their summary again.
    expect(messages.map((m) => [m.body, m.parentId, m.mentions, m.thread])).toEqual([
      ['kok', undefined, undefined, {}],
      ['yanit', undefined, undefined, {}],
    ]);
  });

  it('answers a request with an error code no ErrorCode names, once, and changes nothing', async () => {
    const server = startFakeChatServer();
    const alice = server.addUser('alice');
    const bob = server.addUser('bob');
    const group = server.createGroup(bob, [alice]);
    server.actor(bob).send(group, 'bir');
    const client = await connect(server, alice);
    server.rejectNext(alice, 4242);
    client.send({ rid: 'r1', markRead: { conversationId: group, seq: '1' } });
    client.send({ rid: 'r2', markRead: { conversationId: group, seq: '1' } });
    await flush();
    // With a kind, the rejection waits for a request of that kind.
    server.rejectNext(alice, 4243, { kind: 'sendMessage' });
    client.send({ rid: 'r3', markRead: { conversationId: group, seq: '1' } });
    const send = (rid: string, clientMsgId: string): void => {
      client.send({ rid, sendMessage: { conversationId: group, clientMsgId, body: 'iki' } });
    };
    send('s1', '0190f0a1-0000-7000-8000-000000000b01');
    send('s2', '0190f0a1-0000-7000-8000-000000000b02');
    await flush();
    const replies = client.inbox.filter((f) => f.error !== undefined || f.ack !== undefined);
    expect(replies.map((f) => (f.error ?? f.ack) as Json)).toMatchObject([
      { rid: 'r1', code: 4242, message: 'Rejected by a test hook.' },
      { rid: 'r2' },
      { rid: 'r3' },
      { rid: 's1', code: 4243 },
      { rid: 's2', seq: '2' },
    ]);
    expect(
      server
        .truth(alice)
        .messages.get(group)
        ?.map((m) => m.body),
    ).toEqual(['bir', 'iki']);
  });

  it('allows every "my reaction" state only where the summary says nothing', () => {
    const message = {
      id: 'm',
      conversationId: 'c',
      seq: '1',
      senderId: 's',
      clientMsgId: 'x',
      reactions: [
        { emoji: 'a', count: 2, userIds: ['me', 'u'] },
        { emoji: 'b', count: 2, userIds: ['u', 'v'] },
        { emoji: 'c', count: 9, userIds: ['me'] },
        { emoji: 'd', count: 9, userIds: ['u'] },
      ],
    };
    const allowed = (emoji: string): string[] => [...allowedMyReaction(message, 'me', emoji)];
    expect(['a', 'b', 'c', 'd', 'e'].map(allowed)).toEqual([
      ['yes'],
      ['no'],
      ['yes'],
      ['yes', 'no', 'unknown'],
      ['no'],
    ]);
  });

  it('refuses an edit whose event would not fit one frame, without spending a rev', () => {
    const server = startFakeChatServer({ limits: { maxFrameBytes: 1_500 } });
    const alice = server.addUser('alice');
    const group = server.createGroup(alice, [server.addUser('bob')]);
    const actor = server.actor(alice);
    const { id } = actor.send(group, 'a'.repeat(900));
    expect(() => actor.edit(group, id, 'b'.repeat(1_400))).toThrow(FakeChatRefusal);
    try {
      actor.edit(group, id, 'b'.repeat(1_400));
    } catch (error) {
      expect((error as FakeChatRefusal).code).toBe('ERROR_CODE_LIMIT_EXCEEDED');
    }
    expect(server.truth(alice).messages.get(group)?.[0]?.rev).toBeUndefined();
    expect(actor.edit(group, id, 'b'.repeat(950))).toBe(1);
  });

  it('gives lastEveryoneSeq on a /sync row only from the member visibleFromSeq on', () => {
    const server = startFakeChatServer();
    const alice = server.addUser('alice');
    const bob = server.addUser('bob');
    const carol = server.addUser('carol');
    const dave = server.addUser('dave');
    const group = server.createGroup(alice, [bob]);
    const actor = server.actor(alice);
    actor.send(group, '@everyone', { everyone: true });
    actor.send(group, 'later');
    server.addMembers(alice, group, [carol]); // visibleFromSeq 3, above the mention
    server.addMembers(alice, group, [dave], true); // visibleFromSeq 1
    const row = (userId: string): Json | undefined =>
      (server.httpOk(userId, 'GET', '/api/v1/sync').conversations as Json[]).find(
        (c) => c.id === group,
      );
    expect(row(bob)?.lastEveryoneSeq).toBe('1');
    expect(row(dave)?.lastEveryoneSeq).toBe('1');
    expect(row(carol)?.visibleFromSeq).toBe('3');
    expect(row(carol)).not.toHaveProperty('lastEveryoneSeq');
    actor.send(group, '@everyone again', { everyone: true });
    expect(row(carol)?.lastEveryoneSeq).toBe('3');
  });

  it('gives an added member at most the history its adder can read (K7)', () => {
    const server = startFakeChatServer();
    const alice = server.addUser('alice');
    const [bob, carol, dave] = [
      server.addUser('bob'),
      server.addUser('carol'),
      server.addUser('dave'),
    ];
    const group = server.createGroup(alice, []);
    server.actor(alice).send(group, 'before');
    server.addMembers(alice, group, [bob]);
    server.actor(alice).send(group, 'after');
    server.addMembers(bob, group, [carol], true);
    server.addMembers(alice, group, [dave], true);
    const visibleFrom = (userId: string): unknown =>
      (server.httpOk(userId, 'GET', '/api/v1/sync').conversations as Json[]).find(
        (c) => c.id === group,
      )?.visibleFromSeq;
    expect([bob, carol, dave].map(visibleFrom)).toEqual(['2', '2', '1']);
  });
});
