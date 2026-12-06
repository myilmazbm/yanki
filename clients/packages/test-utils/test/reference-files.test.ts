// The reference server's M4 rules a client can observe (docs/protocol.md "M4: dosyalar"): the
// upload refusals and their order, the send's attachment step, the settling of a scan and the
// download rules, the group rename, the channel-name conflict and `joinedAt`.
import { createHash } from 'node:crypto';
import { describe, expect, it } from 'vitest';
import { ReferenceServer } from '../src/index.js';
import type { ReferenceHttpResponse } from '../src/index.js';

const PART = 8 * 1024 * 1024;
const NOW = 1_725_540_000_000;

function digestOf(bytes: Uint8Array): string {
  return `sha-256=:${createHash('sha256').update(bytes).digest('base64')}:`;
}

function setup(
  featureLevel = 4,
  unscannedDownloadAllowed = false,
): {
  server: ReferenceServer;
  clock: { now: number };
  alice: string;
  bob: string;
  carol: string;
  tokenOf: (user: string) => string;
  dm: string;
  http: (user: string, method: string, path: string, json?: unknown) => ReferenceHttpResponse;
  open: (user: string, json: unknown) => ReferenceHttpResponse;
  put: (user: string, id: string, part: number, bytes: Uint8Array, digest?: string) => number;
  send: (user: string, json: Record<string, unknown>) => Record<string, unknown>;
  upload: (user: string, bytes: Uint8Array, name?: string) => string;
} {
  const clock = { now: NOW };
  const server = new ReferenceServer(
    {},
    { now: () => clock.now, featureLevel, filePolicy: { unscannedDownloadAllowed } },
  );
  const alice = server.addUser('alice');
  const bob = server.addUser('bob');
  const carol = server.addUser('carol');
  const tokens = new Map([alice, bob, carol].map((u) => [u, server.issueToken(u)]));
  const tokenOf = (user: string): string => tokens.get(user) ?? '';
  const http = (
    user: string,
    method: string,
    path: string,
    json?: unknown,
  ): ReferenceHttpResponse => server.request(tokenOf(user), { method, path, json });
  const dm = (
    http(alice, 'POST', '/api/v1/conversations/dm', { userId: bob }).json as {
      conversation: { id: string };
    }
  ).conversation.id;
  const open = (user: string, json: unknown): ReferenceHttpResponse =>
    http(user, 'POST', '/api/v1/uploads', json);
  const put = (
    user: string,
    id: string,
    part: number,
    bytes: Uint8Array,
    digest?: string,
  ): number =>
    server.request(tokenOf(user), {
      method: 'PUT',
      path: `/api/v1/uploads/${id}/parts/${part.toString()}`,
      body: bytes,
      headers: { 'content-digest': digest ?? digestOf(bytes) },
    }).status;
  const connections = new Map<string, number>();
  const send = (user: string, json: Record<string, unknown>): Record<string, unknown> => {
    let id = connections.get(user);
    if (id === undefined) {
      id = server.connect();
      server.receive(
        id,
        JSON.stringify({ rid: 'h', hello: { protoVersion: 1, token: tokenOf(user) } }),
      );
      connections.set(user, id);
    }
    while (server.take(id) !== undefined);
    server.receive(id, JSON.stringify({ rid: 'r', ...json }));
    for (;;) {
      const item = server.take(id);
      if (item === undefined) throw new Error('no answer');
      if ('frame' in item && (item.frame.ack !== undefined || item.frame.error !== undefined))
        return item.frame;
    }
  };
  const upload = (user: string, bytes: Uint8Array, name = 'a.txt'): string => {
    const opened = open(user, {
      conversationId: dm,
      name,
      mediaType: 'text/plain',
      size: bytes.length,
    });
    const id = (opened.json as { upload: { id: string } }).upload.id;
    expect(put(user, id, 1, bytes)).toBe(204);
    expect(http(user, 'POST', `/api/v1/uploads/${id}/complete`).status).toBe(200);
    return id;
  };
  return { server, clock, alice, bob, carol, tokenOf, dm, http, open, put, send, upload };
}

describe('reference server: uploads ("Yükleme (T8)")', () => {
  it('refuses an open in the text order', () => {
    const t = setup();
    const file = { conversationId: t.dm, name: 'a.txt', mediaType: 'text/plain', size: 5 };
    const status = (json: unknown, user = t.alice): [number, unknown] => {
      const r = t.open(user, json);
      return [r.status, (r.json as { code?: string } | undefined)?.code];
    };
    expect(status({ ...file, previewOf: t.dm })).toEqual([400, 'bad_request']); // two forms
    expect(status({ ...file, mediaType: 'Text/Plain' })).toEqual([400, 'bad_request']);
    expect(status({ ...file, width: 3 })).toEqual([400, 'bad_request']); // one dimension
    expect(status({ ...file, name: 'a\u0007.txt' })).toEqual([400, 'bad_request']);
    expect(status(file, t.carol)).toEqual([404, 'not_found']); // not a member
    expect(status({ ...file, size: 100 * 1024 * 1024 + 1 })).toEqual([422, 'limit_exceeded']);
    expect(status({ ...file, name: 'Setup.EXE. ' })).toEqual([422, 'file_type_blocked']);
    expect(status(file)[0]).toBe(201);
  });

  it('records a part once, answers a repeat from the record, and completes repeatably', () => {
    const t = setup();
    const size = PART + 3;
    const opened = t.open(t.alice, {
      conversationId: t.dm,
      name: 'b.bin',
      mediaType: 'application/octet-stream',
      size,
    });
    const id = (opened.json as { upload: { id: string } }).upload.id;
    const one = new Uint8Array(PART).fill(1);
    const two = new Uint8Array([1, 2, 3]);
    expect(t.put(t.alice, id, 2, two, digestOf(new Uint8Array([9, 9, 9])))).toBe(422);
    expect(t.put(t.alice, id, 3, two)).toBe(400); // no such part
    expect(t.put(t.alice, id, 2, new Uint8Array([1, 2]))).toBe(400); // wrong length
    expect(t.put(t.alice, id, 2, two)).toBe(204);
    expect(t.put(t.alice, id, 2, two)).toBe(204); // the record answers
    expect(t.put(t.alice, id, 2, new Uint8Array([3, 2, 1]))).toBe(409);
    expect(t.http(t.alice, 'POST', `/api/v1/uploads/${id}/complete`).json).toMatchObject({
      code: 'parts_missing',
    });
    expect(t.put(t.alice, id, 1, one)).toBe(204);
    const done = t.http(t.alice, 'POST', `/api/v1/uploads/${id}/complete`);
    expect(done.json).toMatchObject({
      upload: { receivedParts: [1, 2], completed: true, attachment: { id, size: String(size) } },
    });
    expect(t.http(t.alice, 'POST', `/api/v1/uploads/${id}/complete`).json).toEqual(done.json);
    // Not the caller's: 404, like a missing one.
    expect(t.http(t.bob, 'GET', `/api/v1/uploads/${id}`).status).toBe(404);
    // Seven days after completion an unbound upload expires.
    t.clock.now += 7 * 24 * 3600 * 1000;
    expect(t.http(t.alice, 'GET', `/api/v1/uploads/${id}`).json).toMatchObject({
      code: 'upload_expired',
    });
  });
});

describe('reference server: the file message and the scan', () => {
  it('binds only acceptable uploads, ignores the ids of a repeat, and settles after the send', () => {
    const t = setup();
    const content = new TextEncoder().encode('hello');
    const mine = t.upload(t.alice, content);
    const theirs = t.upload(t.bob, content);
    const send = (ids: string[], clientMsgId: string): Record<string, unknown> =>
      t.send(t.alice, {
        sendMessage: { conversationId: t.dm, clientMsgId, body: '', attachmentIds: ids },
      });
    const first = '0190f0a1-0000-7000-8000-000000000001';
    expect(send([theirs], first)).toMatchObject({
      error: { code: 'ERROR_CODE_ATTACHMENT_REJECTED' },
    });
    expect(send([mine], first)).toMatchObject({ ack: {} });
    // The Ack of a lost answer: the original wins, the (now bound) ids are not checked again.
    expect(send([mine], first)).toMatchObject({ ack: {} });
    expect(send([mine], '0190f0a1-0000-7000-8000-000000000002')).toMatchObject({
      error: { code: 'ERROR_CODE_ATTACHMENT_REJECTED' },
    });
    const path = `/api/v1/conversations/${t.dm}/attachments/${mine}`;
    expect(t.http(t.bob, 'GET', path).json).toMatchObject({ code: 'file_unavailable' });
    expect(t.http(t.alice, 'DELETE', `/api/v1/uploads/${mine}`).json).toMatchObject({
      code: 'conflict',
    });
    t.server.scanSettle('clean');
    const download = t.http(t.bob, 'GET', path);
    expect(download.status).toBe(200);
    expect(new TextDecoder().decode(download.bytes)).toBe('hello');
    expect(download.headers).toMatchObject({
      'content-type': 'application/octet-stream',
      'content-disposition': `attachment; filename="a.txt"; filename*=UTF-8''a.txt`,
      'x-content-type-options': 'nosniff',
    });
    const ranged = t.server.request(t.tokenOf(t.bob), {
      method: 'GET',
      path,
      headers: { range: 'bytes=1-2' },
    });
    expect([
      ranged.status,
      new TextDecoder().decode(ranged.bytes),
      ranged.headers['content-range'],
    ]).toEqual([206, 'el', 'bytes 1-2/5']);
    const outside = t.server.request(t.tokenOf(t.bob), {
      method: 'GET',
      path,
      headers: { range: 'bytes=9-' },
    });
    expect([outside.status, outside.headers['content-range']]).toEqual([416, 'bytes */5']);
    // A malformed range (last before first) is ignored, RFC 9110: the whole file.
    const malformed = t.server.request(t.tokenOf(t.bob), {
      method: 'GET',
      path,
      headers: { range: 'bytes=3-1' },
    });
    expect([malformed.status, malformed.headers['content-range']]).toEqual([200, undefined]);
    expect(t.http(t.carol, 'GET', path).status).toBe(404);
    // The history shows the file message with its state.
    const page = t.http(t.bob, 'GET', `/api/v1/conversations/${t.dm}/messages`).json as {
      messages: Record<string, unknown>[];
    };
    expect(page.messages[0]).toMatchObject({
      kind: 'MESSAGE_KIND_FILE',
      rev: '1',
      attachments: [{ id: mine, state: 'ATTACHMENT_STATE_CLEAN' }],
    });
  });

  it('serves no harmful file and no preview before a clean thumbnail', () => {
    const t = setup();
    const file = t.upload(t.alice, new TextEncoder().encode('x'), 'p.png');
    const thumb = t.open(t.alice, { previewOf: file, mediaType: 'image/png', size: 2 });
    const thumbId = (thumb.json as { upload: { id: string } }).upload.id;
    expect(t.put(t.alice, thumbId, 1, new Uint8Array([1, 2]))).toBe(204);
    expect(t.http(t.alice, 'POST', `/api/v1/uploads/${thumbId}/complete`).status).toBe(200);
    t.send(t.alice, {
      sendMessage: {
        conversationId: t.dm,
        clientMsgId: '0190f0a1-0000-7000-8000-000000000003',
        attachmentIds: [file],
      },
    });
    const preview = `/api/v1/conversations/${t.dm}/attachments/${file}/preview`;
    expect(t.http(t.bob, 'GET', preview).status).toBe(404);
    t.server.scanSettle('harmful');
    expect(t.http(t.bob, 'GET', preview).status).toBe(404);
    expect(
      t.http(t.alice, 'GET', `/api/v1/conversations/${t.dm}/attachments/${file}`).json,
    ).toMatchObject({
      code: 'file_unavailable',
    });
  });
});

describe('reference server: the preview and the cancel (m4-level4)', () => {
  // The flow m4_preview_rules pins the default policy on both runners; a flow cannot turn the
  // policy on, so the allowed half of K5 for a thumbnail is pinned here (and on the .NET node by
  // FilePathTests).
  it('serves a not-scanned thumbnail only while the policy allows unscanned downloads', () => {
    for (const allowed of [false, true]) {
      const t = setup(4, allowed);
      const file = t.upload(t.alice, new TextEncoder().encode('x'), 'p.png');
      t.send(t.alice, {
        sendMessage: {
          conversationId: t.dm,
          clientMsgId: '0190f0a1-0000-7000-8000-000000000004',
          attachmentIds: [file],
        },
      });
      t.server.scanSettle('clean');
      const thumb = t.open(t.alice, { previewOf: file, mediaType: 'image/png', size: 2 });
      const thumbId = (thumb.json as { upload: { id: string } }).upload.id;
      expect(t.put(t.alice, thumbId, 1, new Uint8Array([1, 2]))).toBe(204);
      expect(t.http(t.alice, 'POST', `/api/v1/uploads/${thumbId}/complete`).status).toBe(200);
      t.server.scanSettle('not-scanned');
      const page = t.http(t.bob, 'GET', `/api/v1/conversations/${t.dm}/messages`).json as {
        messages: Record<string, unknown>[];
      };
      // The flag does not follow the policy: it says a usable thumbnail exists.
      expect(page.messages[0]).toMatchObject({ attachments: [{ id: file, hasPreview: true }] });
      const preview = t.http(
        t.bob,
        'GET',
        `/api/v1/conversations/${t.dm}/attachments/${file}/preview`,
      );
      expect(preview.status).toBe(allowed ? 200 : 404);
      // A completed thumbnail of a bound file lives with the message.
      expect(t.http(t.alice, 'DELETE', `/api/v1/uploads/${thumbId}`).status).toBe(409);
    }
  });

  it('cancels the thumbnails of a cancelled file with it', () => {
    const t = setup();
    const opened = t.open(t.alice, {
      conversationId: t.dm,
      name: 'p.png',
      mediaType: 'image/png',
      size: 1,
    });
    const file = (opened.json as { upload: { id: string } }).upload.id;
    const thumb = t.open(t.alice, { previewOf: file, mediaType: 'image/png', size: 2 });
    const thumbId = (thumb.json as { upload: { id: string } }).upload.id;
    expect(t.put(t.alice, thumbId, 1, new Uint8Array([1, 2]))).toBe(204);
    expect(t.http(t.alice, 'DELETE', `/api/v1/uploads/${file}`).status).toBe(204);
    expect(t.http(t.alice, 'POST', `/api/v1/uploads/${thumbId}/complete`).status).toBe(404);
    expect(t.http(t.alice, 'DELETE', `/api/v1/uploads/${thumbId}`).status).toBe(404);
  });
});

describe('reference server: the carried contract items (T16)', () => {
  it('renames a group, refuses a visible channel-name clash, writes joinedAt at level 4 only', () => {
    const t = setup();
    const group = (
      t.http(t.alice, 'POST', '/api/v1/conversations/group', {
        requestId: '0190f0a1-0000-7000-8000-0000000000a1',
        memberUserIds: [t.bob],
        title: 'Eski',
      }).json as { conversation: { id: string } }
    ).conversation.id;
    expect(
      t.http(t.bob, 'PATCH', `/api/v1/conversations/${group}`, { title: 'Yeni' }).json,
    ).toMatchObject({
      conversation: { title: 'Yeni' },
    });
    expect(t.http(t.carol, 'PATCH', `/api/v1/conversations/${group}`, { title: 'X' }).status).toBe(
      404,
    );
    expect(t.http(t.alice, 'PATCH', `/api/v1/conversations/${t.dm}`, { title: 'X' }).status).toBe(
      400,
    );
    const sync = t.http(t.alice, 'GET', '/api/v1/sync').json as {
      conversations: { joinedAt?: string }[];
    };
    expect(sync.conversations.every((c) => c.joinedAt === new Date(NOW).toISOString())).toBe(true);

    const team = (
      t.http(t.alice, 'POST', '/api/v1/teams', {
        requestId: '0190f0a1-0000-7000-8000-0000000000b1',
        name: 'Takım',
      }).json as { team: { id: string } }
    ).team.id;
    t.http(t.alice, 'POST', `/api/v1/teams/${team}/members`, { userIds: [t.bob] });
    const channel = (body: Record<string, unknown>, user = t.alice): ReferenceHttpResponse =>
      t.http(user, 'POST', `/api/v1/teams/${team}/channels`, body);
    expect(
      channel({
        requestId: '0190f0a1-0000-7000-8000-0000000000c1',
        title: 'Gizli',
        visibility: 'private',
      }).status,
    ).toBe(201);
    // Bob cannot see the private channel: the same folded name is allowed for him.
    expect(
      channel(
        { requestId: '0190f0a1-0000-7000-8000-0000000000c2', title: 'GİZLİ', visibility: 'public' },
        t.bob,
      ).status,
    ).toBe(201);
    // Alice sees both: a clash.
    expect(
      channel({
        requestId: '0190f0a1-0000-7000-8000-0000000000c3',
        title: 'gizli',
        visibility: 'public',
      }).json,
    ).toMatchObject({
      code: 'conflict',
    });

    const level3 = setup(3);
    const row = level3.http(level3.alice, 'GET', '/api/v1/sync').json as {
      conversations: Record<string, unknown>[];
    };
    expect(row.conversations[0]).not.toHaveProperty('joinedAt');
    expect(level3.open(level3.alice, {}).status).toBe(404);
  });
});
