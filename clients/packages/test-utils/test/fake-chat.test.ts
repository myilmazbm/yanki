import { describe, expect, it } from 'vitest';
import { FakeChatRefusal, flush, startFakeChatServer } from '../src/index.js';
import type { FakeChatChaos, FakeChatServer } from '../src/index.js';

/**
 * The fake chat server's M3 additions that a client test relies on without seeing them: a seed
 * reproduces a chaotic run exactly, hints follow their class when the outbound queue overflows,
 * a node below feature level 3 behaves as an M2 node, an unknown error code reaches the client,
 * and a write whose event would not fit one frame is refused without spending a rev.
 */

type Json = Record<string, unknown>;

interface RawClient {
  inbox: Json[];
  closed: () => number | undefined;
  send(frame: Json): void;
}

/** A bare protocol client on the fake's sockets (what the chaos is applied to). */
async function connect(server: FakeChatServer, userId: string): Promise<RawClient> {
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
    JSON.stringify({ rid: 'hello', hello: { protoVersion: 1, token: server.token(userId) } }),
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
    expect(client.inbox.slice(before)).toEqual([
      { id: expect.any(String), resyncRequired: { conversationIds: [generalId] } },
    ]);
  });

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
});
