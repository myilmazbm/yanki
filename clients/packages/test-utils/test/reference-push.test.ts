// The reference server's M5 rules that no flow shows (m5-integration): the re-announcement skips a
// ring whose time is over, and the push notification's content (docs/protocol.md "Arama ipucu
// (T1)" server rule (i), "Cihazlar ve web push (T15)").
import { describe, expect, it } from 'vitest';
import { ReferenceServer } from '../src/index.js';

const NOW = 1_725_540_000_000;

function setup(): {
  server: ReferenceServer;
  clock: { now: number };
  alice: string;
  bob: string;
  dm: string;
  token: (user: string) => string;
} {
  const clock = { now: NOW };
  const server = new ReferenceServer({}, { now: () => clock.now, featureLevel: 5 });
  const alice = server.addUser('alice');
  const bob = server.addUser('bob');
  const tokens = new Map([alice, bob].map((u) => [u, server.issueToken(u)]));
  const token = (user: string): string => tokens.get(user) ?? '';
  const created = server.http(token(alice), 'POST', '/api/v1/conversations/dm', { userId: bob });
  const dm = (created.json as { conversation: { id: string } }).conversation.id;
  return { server, clock, alice, bob, dm, token };
}

function hintsOf(server: ReferenceServer, connection: number): number {
  let hints = 0;
  for (let item = server.take(connection); item !== undefined; item = server.take(connection))
    if ('frame' in item && item.frame.callHint !== undefined) hints += 1;
  return hints;
}

describe('the reference server (M5)', () => {
  it('re-announces a ring only while its time is not over', () => {
    const { server, clock, alice, bob, dm, token } = setup();
    const bobs = server.connect();
    server.receive(
      bobs,
      JSON.stringify({ rid: 'h', hello: { protoVersion: 1, token: token(bob) } }),
    );
    const started = server.http(token(alice), 'POST', `/api/v1/conversations/${dm}/calls`, {
      requestId: '0190f0a1-0000-7000-8000-700000006001',
      mode: 'ring',
    });
    expect(started.status).toBe(201);
    hintsOf(server, bobs);

    server.reannounceCalls();
    expect(hintsOf(server, bobs)).toBe(1);

    // The deadline passed and nothing ended the ring yet: nothing announces it again.
    clock.now += 30_000;
    server.reannounceCalls();
    expect(hintsOf(server, bobs)).toBe(0);
  });

  it('answers the notification content from the conversation the caller can see', () => {
    const { server, alice, bob, dm, token } = setup();
    const aliceConnection = server.connect();
    server.receive(
      aliceConnection,
      JSON.stringify({ rid: 'h', hello: { protoVersion: 1, token: token(alice) } }),
    );
    server.receive(
      aliceConnection,
      JSON.stringify({
        rid: 's',
        sendMessage: {
          conversationId: dm,
          clientMsgId: '0190f0a1-0000-7000-8000-700000006011',
          body: 'x'.repeat(199) + '\u{1F600}',
        },
      }),
    );
    let messageId = '';
    for (
      let item = server.take(aliceConnection);
      item !== undefined;
      item = server.take(aliceConnection)
    )
      if ('frame' in item && item.frame.ack?.id !== undefined) messageId = item.frame.ack.id;
    expect(messageId).not.toBe('');

    const read = (user: string, body: unknown): { status: number; json: unknown } =>
      server.http(token(user), 'POST', '/api/v1/push/notification', body);

    // A DM has no title; the text is cut at 200 UTF-16 units without splitting the emoji's pair.
    expect(read(bob, { kind: 'message', conversationId: dm, messageId })).toEqual({
      status: 200,
      json: { conversationType: 'dm', senderName: 'alice', text: 'x'.repeat(199) },
      headers: { 'content-type': 'application/json' },
    });
    expect(read(bob, { kind: 'message', conversationId: dm }).status).toBe(400);
    expect(read(bob, { kind: 'incoming_call', conversationId: dm, callId: messageId }).status).toBe(
      404,
    );
    const outsider = server.issueToken(server.addUser('carol'));
    expect(
      server.http(outsider, 'POST', '/api/v1/push/notification', {
        kind: 'message',
        conversationId: dm,
        messageId,
      }).status,
    ).toBe(404);
  });

  it('lists the stored mentions whose token is in the text, and the stored everyone flag (P38 b, P44)', () => {
    const { server, alice, bob, dm, token } = setup();
    const carol = server.addUser('carol');
    const unknown = '0190f0a1-0000-7000-8000-700000006099';
    const connection = server.connect();
    server.receive(
      connection,
      JSON.stringify({ rid: 'h', hello: { protoVersion: 1, token: token(alice) } }),
    );
    const read = (clientMsgId: string, body: string, mentions: object) => {
      server.receive(
        connection,
        JSON.stringify({
          rid: clientMsgId,
          sendMessage: { conversationId: dm, clientMsgId, body, mentions },
        }),
      );
      let messageId = '';
      for (let item = server.take(connection); item !== undefined; item = server.take(connection))
        if ('frame' in item && item.frame.ack?.id !== undefined) messageId = item.frame.ack.id;
      return server.http(token(bob), 'POST', '/api/v1/push/notification', {
        kind: 'message',
        conversationId: dm,
        messageId,
      }).json as { mentionNames?: unknown; mentionsEveryone?: unknown };
    };
    // An unknown listed id has no name; an unlisted token and an everyone token without the flag
    // are not named.
    const unflagged = read(
      '0190f0a1-0000-7000-8000-700000006012',
      `<@${carol}> <@${unknown}> <@everyone> <@${alice}>`,
      { userIds: [unknown, carol, bob] },
    );
    expect(unflagged.mentionNames).toEqual([{ id: unknown }, { id: carol, displayName: 'carol' }]);
    expect(unflagged.mentionsEveryone).toBeUndefined();
    const flagged = read('0190f0a1-0000-7000-8000-700000006013', 'see <@everyone>', {
      everyone: true,
    });
    expect(flagged.mentionNames).toBeUndefined();
    expect(flagged.mentionsEveryone).toBe(true);
  });
});
