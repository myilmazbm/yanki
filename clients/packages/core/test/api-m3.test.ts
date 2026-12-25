import { describe, expect, it } from 'vitest';
import { auditDigest as referenceDigest, startFakeChatServer } from '@yanki/test-utils';
import type { FakeChatServer } from '@yanki/test-utils';
import {
  createAdminApi,
  createChatApi,
  createChatClient,
  createDirectoryApi,
  createOpsApi,
  createSearchApi,
  createTeamsApi,
  isYankiApiError,
  isYankiFeatureLevelError,
  MemoryStorage,
  parseSearchInput,
} from '../src/index.js';
import { messageFromJson, UNKNOWN_MESSAGE_KIND } from '../src/api/message.js';
import type { ApiOptions, HttpFetch, HttpRequestInitLike, YankiApiError } from '../src/index.js';

/**
 * The HTTP modules of M3 (m3-client-model) against the reference server of `@yanki/test-utils`
 * (the protocol taken literally), and the routes it does not serve (client errors, admin) against
 * answers written from the generated OpenAPI types.
 */

const BASE = 'https://yanki.corp.example';

function as(server: FakeChatServer, userId: string): ApiOptions {
  return {
    baseUrl: BASE,
    fetch: server.fetch,
    getToken: () => Promise.resolve(server.token(userId)),
  };
}

async function rejection(promise: Promise<unknown>): Promise<YankiApiError> {
  const error: unknown = await promise.then(
    () => undefined,
    (e: unknown) => e,
  );
  if (!isYankiApiError(error)) throw new Error(`expected a YankiApiError, got ${String(error)}`);
  return error;
}

describe('a query typed with half a surrogate pair (cut in the middle of an emoji)', () => {
  it('searches messages and people for the well-formed text', async () => {
    const urls: string[] = [];
    const options: ApiOptions = {
      baseUrl: BASE,
      getToken: () => Promise.resolve('token'),
      fetch: (url) => {
        urls.push(url);
        return Promise.reject(new Error('offline'));
      },
    };
    await createSearchApi(options)
      .search({ q: 'plan \ud83d' })
      .catch(() => undefined);
    await createDirectoryApi(options)
      .search('ay\udc4de')
      .catch(() => undefined);
    expect(urls.map((url) => new URL(url).searchParams.get('q'))).toEqual([
      'plan \ufffd',
      'ay\ufffde',
    ]);
  });
});

describe('ChatApi M3 reads (reference server)', () => {
  it('parses M3 message fields, the myReactions envelope, the thread page, reaction detail and the audit digest', async () => {
    const server = startFakeChatServer();
    const ali = server.addUser('ali');
    const others = ['b', 'c', 'd', 'e', 'f', 'g'].map((name) => server.addUser(name));
    const group = server.createGroup(ali, others, 'Ekip');
    const aliActor = server.actor(ali);
    const root = aliActor.send(group, 'kök', { mentions: [others[0] ?? ''] });
    const reply = server.actor(others[0] ?? '').send(group, 'yanıt', { parentId: root.id });
    aliActor.edit(group, root.id, 'kök (düzenlendi)', {
      mentions: [others[1] ?? ''],
      everyone: true,
    });
    // Six users react with one emoji: the summary entry is incomplete (at most 5 ids), so the
    // page carries the caller's emojis of that message in `myReactions`.
    for (const user of [ali, ...others.slice(0, 5)]) server.actor(user).react(group, root.id, '👍');

    const api = createChatApi(as(server, ali));
    const page = await api.history(group, { limit: 10 });
    const [first, second] = page.messages;
    expect(first?.id).toBe(root.id);
    expect(first?.editedAt).toBeTypeOf('number');
    expect(first?.mentions).toEqual({ userIds: [others[1]], everyone: true });
    expect(first?.reactions?.[0]).toMatchObject({ emoji: '👍', count: 6 });
    expect(first?.reactions?.[0]?.userIds).toHaveLength(5);
    expect(first?.thread).toEqual({
      replyCount: 1,
      lastReplySeq: BigInt(reply.seq),
      lastReplyAt: second?.createdAt,
    });
    expect(first).not.toHaveProperty('parentId');
    expect(first).not.toHaveProperty('deletedByModerator');
    expect(second?.parentId).toBe(root.id);
    expect(second).not.toHaveProperty('thread');
    expect(page.myReactions).toEqual(new Map([[root.id, ['👍']]]));
    expect(typeof page.rangeTo).toBe('bigint');

    const changes = await api.changes(group, 0n);
    expect(changes.myReactions?.get(root.id)).toEqual(['👍']);
    expect(changes.changes.map((m) => m.id)).toEqual([root.id]);

    const thread = await api.thread(group, root.id, { limit: 10 });
    expect(thread.root?.id).toBe(root.id);
    expect(thread.replies.map((m) => m.id)).toEqual([reply.id]);
    expect(thread.rangeTo).toBe(BigInt(reply.seq));
    expect(thread.hasMore).toBe(false);
    expect(thread.myReactions.get(root.id)).toEqual(['👍']);

    const reactors: string[] = [];
    let cursor: string | undefined;
    do {
      const users = await api.reactionUsers(group, root.id, '👍', {
        limit: 4,
        ...(cursor === undefined ? {} : { cursor }),
      });
      expect(users.emoji).toBe('👍');
      reactors.push(...users.userIds);
      cursor = users.nextCursor;
    } while (cursor !== undefined);
    expect(new Set(reactors)).toEqual(new Set([ali, ...others.slice(0, 5)]));

    const audit = await api.auditDigest(group, 1n, 1000n);
    const stored = await api.history(group, { limit: 100 });
    expect(audit).toEqual({
      fromSeq: 1n,
      toSeq: BigInt(reply.seq),
      lastRev: changes.rangeToRev,
      count: 2,
      digest: referenceDigest(
        stored.messages.map((m) => ({ seq: m.seq.toString(), id: m.id, rev: m.rev.toString() })),
      ),
    });
  });
});

describe('message kind', () => {
  it('keeps a known kind, and reads a kind name it does not know as unsupported', () => {
    const json = {
      id: '0190F0A1-0000-7000-8000-000000000001',
      conversationId: '0190f0a1-0000-7000-8000-000000000002',
      seq: '1',
      senderId: '0190f0a1-0000-7000-8000-000000000003',
      clientMsgId: '0190f0a1-0000-7000-8000-000000000004',
      createdAt: '2026-12-01T10:00:00Z',
    };
    expect(messageFromJson(json)).not.toHaveProperty('kind');
    expect(messageFromJson({ ...json, kind: 'MESSAGE_KIND_FILE' }).kind).toBe(2);
    expect(messageFromJson({ ...json, kind: 'MESSAGE_KIND_POLL' }).kind).toBe(UNKNOWN_MESSAGE_KIND);
    expect(messageFromJson({ ...json, thread: {} }).thread).toEqual({
      replyCount: 0,
      lastReplySeq: 0n,
    });
    expect(messageFromJson(json).id).toBe('0190f0a1-0000-7000-8000-000000000001');
  });

  it('M5: a call card keeps exactly what the wire carries; a later level’s kind or outcome reads as 0', () => {
    const json = {
      id: '0190f0a1-0000-7000-8000-000000000001',
      conversationId: '0190f0a1-0000-7000-8000-000000000002',
      seq: '1',
      senderId: '0190f0a1-0000-7000-8000-000000000003',
      clientMsgId: '0190f0a1-0000-7000-8000-000000000004',
      createdAt: '2026-12-01T10:00:00Z',
      kind: 'MESSAGE_KIND_CALL',
    };
    // A card without a duration (never active), with an upper-case id.
    expect(
      messageFromJson({
        ...json,
        call: {
          callId: '0190F0A1-0000-7000-8000-0000000000CA',
          kind: 'CALL_KIND_GROUP',
          outcome: 'CALL_OUTCOME_MISSED',
          startedAt: '2026-12-01T09:59:30.250Z',
        },
      }).call,
    ).toStrictEqual({
      callId: '0190f0a1-0000-7000-8000-0000000000ca',
      kind: 2,
      outcome: 2,
      startedAt: Date.parse('2026-12-01T09:59:30.250Z'),
    });
    expect(
      messageFromJson({
        ...json,
        call: { callId: json.id, kind: 'CALL_KIND_HUDDLE', outcome: 'CALL_OUTCOME_LATER' },
      }).call,
    ).toStrictEqual({ callId: json.id, kind: 0, outcome: 0, startedAt: 0 });
    // A call-kind message without a card (a deleted card): the kind, no `call` key.
    const bare = messageFromJson(json);
    expect(bare.kind).toBe(3);
    expect(bare).not.toHaveProperty('call');
  });
});

describe('TeamsApi (reference server)', () => {
  it('calls every team and channel route and parses the answers', async () => {
    const server = startFakeChatServer();
    const owner = server.addUser('owner');
    const member = server.addUser('member');
    const extra = server.addUser('extra');
    const teams = createTeamsApi(as(server, owner));
    const asMember = createTeamsApi(as(server, member));

    const requestId = '0190f0a1-0000-7000-8000-000000000001';
    const created = await teams.create({ requestId, name: 'Takım', description: 'Açıklama' });
    expect(created.created).toBe(true);
    expect(created.team).toMatchObject({ name: 'Takım', description: 'Açıklama', role: 'owner' });
    expect(created.general).toMatchObject({
      id: created.team.generalChannelId,
      type: 'channel',
      general: true,
    });
    expect(created.general).not.toHaveProperty('muted');
    const again = await teams.create({ requestId, name: 'Takım' });
    expect(again.created).toBe(false);
    const teamId = created.team.id;

    expect((await teams.list()).map((t) => t.id)).toEqual([teamId]);
    expect(await teams.update(teamId, { description: '' })).not.toHaveProperty('description');
    expect((await teams.get(teamId)).name).toBe('Takım');
    expect(await teams.addMembers(teamId, [member, extra])).toEqual(
      expect.arrayContaining([member, extra]),
    );
    const first = await teams.members(teamId, { limit: 2 });
    expect(first.items).toHaveLength(2);
    expect(first.nextCursor).toBeTypeOf('string');
    const rest = await teams.members(teamId, { limit: 2, cursor: first.nextCursor ?? '' });
    expect(rest.nextCursor).toBeUndefined();
    expect([...first.items, ...rest.items].map((m) => m.userId).sort()).toEqual(
      [owner, member, extra].sort(),
    );
    await teams.setRole(teamId, member, 'owner');
    await teams.setRole(teamId, member, 'member');

    const channel = await teams.createChannel(teamId, {
      requestId: '0190f0a1-0000-7000-8000-000000000002',
      title: 'Duyurular',
      visibility: 'public',
      topic: 'Konu',
    });
    expect(channel.created).toBe(true);
    expect(channel.conversation).toMatchObject({
      teamId,
      visibility: 'public',
      topic: 'Konu',
      role: 'owner',
    });
    const channelId = channel.conversation.id;
    const listed = await teams.channels(teamId);
    expect(listed.items.map((c) => c.general)).toEqual([true, false]);
    expect(listed.items[1]).toMatchObject({
      id: channelId,
      title: 'Duyurular',
      isMember: true,
      memberCount: 1,
      archived: false,
    });

    expect((await asMember.joinChannel(channelId)).id).toBe(channelId);
    await asMember.leaveChannel(channelId);
    const added = await teams.addChannelMembers(channelId, [member]);
    expect(added.added).toEqual([member]);
    expect(typeof added.membersRev).toBe('bigint');
    expect((await teams.setChannelRole(channelId, member, 'admin')).membersRev).toBeGreaterThan(
      added.membersRev,
    );
    await teams.removeChannelMember(channelId, member);
    expect(await teams.updateChannel(channelId, { topic: '', archived: true })).toMatchObject({
      archived: true,
    });
    const settings = await teams.updateSettings(channelId, { muted: true, notifyLevel: 'none' });
    expect(settings).toMatchObject({ muted: true, notifyLevel: 'none', archived: true });
    expect(settings).not.toHaveProperty('topic');
    await teams.removeMember(teamId, extra);

    // Errors keep the protocol's status and code.
    const missing = await rejection(teams.get('0190f0a1-0000-7000-8000-0000000000ff'));
    expect([missing.status, missing.code, missing.transient]).toEqual([404, 'not_found', false]);
    const forbidden = await rejection(asMember.update(teamId, { name: 'x' }));
    expect([forbidden.status, forbidden.code]).toEqual([403, 'forbidden']);
  });
});

describe('DirectoryApi and SearchApi (reference server)', () => {
  it('resolves, searches users and searches messages', async () => {
    const server = startFakeChatServer();
    const ali = server.addUser('ali');
    const cagla = server.reference.addUser('cagla', {
      displayName: 'Çağla Yılmaz',
      upn: 'cagla@corp.example',
      active: true,
    });
    const directory = createDirectoryApi(as(server, ali));
    const resolved = await directory.resolve([
      cagla.toUpperCase(),
      '0190f0a1-0000-7000-8000-0000000000ff',
    ]);
    expect(resolved).toEqual([
      { id: cagla, displayName: 'Çağla Yılmaz', upn: 'cagla@corp.example', active: true },
    ]);
    expect((await directory.search('ÇAĞ')).map((u) => u.id)).toEqual([cagla]);

    const group = server.createGroup(ali, [cagla]);
    const sent = server.actor(cagla).send(group, 'toplantı zarzavat notları');
    const search = createSearchApi(as(server, ali));
    const page = await search.search({
      q: 'zarzavat',
      from: [cagla],
      in: group,
      after: 0,
      limit: 5,
    });
    expect(page.results).toHaveLength(1);
    const [result] = page.results;
    expect(result).toMatchObject({
      messageId: sent.id,
      conversationId: group,
      seq: BigInt(sent.seq),
      senderId: cagla,
    });
    expect(result?.snippet.slice(result.highlights[0]?.start, result.highlights[0]?.end)).toBe(
      'zarzavat',
    );
    expect(page.nextCursor).toBeUndefined();
    const bad = await rejection(search.search({}));
    expect([bad.status, bad.code]).toEqual([400, 'bad_request']);
  });

  it('sends has=file and reads the files of a hit (M4)', async () => {
    const id = '0190f0a1-0000-7000-8000-000000000001';
    const { fetch, requests } = scripted([
      {
        status: 200,
        body: {
          results: [
            {
              messageId: id,
              conversationId: id,
              seq: '2',
              senderId: id,
              createdAt: '2026-12-01T10:00:00Z',
              snippet: '',
              highlights: [],
              attachments: [
                {
                  name: 'rapor_2024.final.xlsx',
                  mediaType: 'application/vnd.ms-excel',
                  size: '5000000000',
                  highlights: [{ start: 11, end: 16 }],
                },
              ],
            },
          ],
        },
      },
    ]);
    const page = await createSearchApi({ baseUrl: BASE, fetch }).search({
      q: 'final',
      has: 'file',
    });
    expect(requests[0]?.url).toBe(`${BASE}/api/v1/search?q=final&has=file`);
    expect(page.results[0]?.attachments).toEqual([
      {
        name: 'rapor_2024.final.xlsx',
        mediaType: 'application/vnd.ms-excel',
        size: 5000000000n,
        highlights: [{ start: 11, end: 16 }],
      },
    ]);
  });
});

describe('parseSearchInput', () => {
  const resolvers = {
    user: (text: string): Promise<string[]> =>
      Promise.resolve(text === 'Ali Veli' || text === 'ali' ? ['ID-ALI'] : []),
    conversation: (text: string): Promise<string | undefined> =>
      Promise.resolve(text === 'genel' ? 'ID-GENEL' : undefined),
  };
  const now = new Date(2026, 11, 1, 15, 30).getTime(); // 1 December 2026, 15:30 local

  it('takes the filters out, resolves them and keeps the rest of q as typed', async () => {
    const parsed = await parseSearchInput(
      '  rapor  FROM:"Ali Veli" "toplantı  notu" in:#genel before:02.12.2026 after:2026-11-30 from:@ali taslak',
      resolvers,
      now,
    );
    expect(parsed.unresolved).toEqual([]);
    expect(parsed.query).toEqual({
      q: 'rapor "toplantı  notu" taslak',
      from: ['id-ali'],
      in: 'id-genel',
      before: new Date(2026, 11, 2).getTime(),
      after: new Date(2026, 10, 30).getTime(), // the named day is included, as on the wire
    });
  });

  it('reports what it cannot read and leaves it out; quoted filters are text', async () => {
    const parsed = await parseSearchInput(
      'from:nobody in:genel in:genel before:31.02.2026 after:dün after:bugün after: "from:ali" x"in:y z"',
      resolvers,
      now,
    );
    expect(parsed.unresolved).toEqual([
      { filter: 'from', value: 'nobody' },
      { filter: 'in', value: 'genel' },
      { filter: 'before', value: '31.02.2026' },
      { filter: 'after', value: '' },
    ]);
    expect(parsed.query).toEqual({
      q: '"from:ali" x"in:y z"',
      in: 'id-genel',
      after: new Date(2026, 11, 1).getTime(), // the tighter of yesterday and today: today 00:00
    });
  });

  it('reads has:file and reports any other value (M4)', async () => {
    const parsed = await parseSearchInput('rapor HAS:File has:link', resolvers, now);
    expect(parsed.query).toEqual({ q: 'rapor', has: 'file' });
    expect(parsed.unresolved).toEqual([{ filter: 'has', value: 'link' }]);
  });

  it('uses an RFC 3339 instant as is', async () => {
    const parsed = await parseSearchInput('before:2026-12-01T10:00:00+03:00', resolvers, now);
    expect(parsed.query).toEqual({ before: Date.parse('2026-12-01T07:00:00Z') });
    expect(
      (await parseSearchInput('before:2026-12-01T10:00:00', resolvers, now)).unresolved,
    ).toHaveLength(1);
  });
});

/** A fetch that records each request and answers from a list (bodies as the generated types). */
function scripted(
  answers: { status: number; body?: unknown; headers?: Record<string, string> }[],
): { fetch: HttpFetch; requests: { url: string; init: HttpRequestInitLike }[] } {
  const requests: { url: string; init: HttpRequestInitLike }[] = [];
  const fetch: HttpFetch = (url, init) => {
    requests.push({ url, init });
    const answer = answers.shift();
    if (answer === undefined) return Promise.reject(new TypeError('network down'));
    const headers = answer.headers ?? {};
    return Promise.resolve({
      status: answer.status,
      ok: answer.status >= 200 && answer.status < 300,
      headers: { get: (name: string) => headers[name] ?? null },
      text: () => Promise.resolve(answer.body === undefined ? '' : JSON.stringify(answer.body)),
      json: () => Promise.resolve(answer.body),
    });
  };
  return { fetch, requests };
}

describe('error mapping', () => {
  it('maps codes, Retry-After, an unknown code (permanent, P1), a body-less 5xx and no response', async () => {
    const { fetch } = scripted([
      {
        status: 429,
        body: { title: 'Too Many Requests', status: 429, code: 'rate_limited', retryAfterMs: 1500 },
      },
      {
        status: 429,
        body: { title: 'x', status: 429, code: 'rate_limited' },
        headers: { 'Retry-After': '3' },
      },
      { status: 503, body: { title: 'x', status: 503, code: 'quota_exhausted' } },
      { status: 502 },
      { status: 200, body: { teams: [{ id: 'x' }] } },
    ]);
    const teams = createTeamsApi({ baseUrl: BASE, fetch });
    const limited = await rejection(teams.list());
    expect([limited.reason, limited.code, limited.retryAfterMs, limited.transient]).toEqual([
      'http',
      'rate_limited',
      1500,
      true,
    ]);
    expect((await rejection(teams.list())).retryAfterMs).toBe(3000);
    const unknown = await rejection(teams.list());
    expect([unknown.reason, unknown.status, unknown.code, unknown.transient]).toEqual([
      'protocol',
      503,
      undefined,
      false,
    ]);
    const gateway = await rejection(teams.list());
    expect([gateway.reason, gateway.status, gateway.transient]).toEqual(['http', 502, true]);
    const broken = await rejection(teams.list());
    expect([broken.reason, broken.transient]).toEqual(['protocol', false]);
    expect(broken.message).not.toContain('x');
    const down = await rejection(teams.list());
    expect([down.reason, down.transient]).toEqual(['transport', true]);
  });
});

describe('OpsApi and AdminApi (routes the reference server does not serve)', () => {
  it('sends the client error report as the generated request type', async () => {
    const { fetch, requests } = scripted([{ status: 204 }]);
    await createOpsApi({
      baseUrl: BASE,
      fetch,
      getToken: () => Promise.resolve('t'),
    }).reportClientError({
      kind: 'audit_completed',
      message: 'loss audit completed',
      occurredAt: Date.parse('2026-12-01T10:00:00Z'),
      platform: 'web',
      context: { conversations: 3 },
      audit: { conversationsChecked: 3, mismatches: 0, failedOperations: 1 },
    });
    expect(requests[0]?.url).toBe(`${BASE}/api/v1/client-errors`);
    expect(requests[0]?.init.method).toBe('POST');
    expect(requests[0]?.init.headers.Authorization).toBe('Bearer t');
    expect(JSON.parse(requests[0]?.init.body ?? '')).toEqual({
      kind: 'audit_completed',
      message: 'loss audit completed',
      occurredAt: '2026-12-01T10:00:00.000Z',
      platform: 'web',
      context: { conversations: 3 },
      audit: { conversationsChecked: 3, mismatches: 0, failedOperations: 1 },
    });
  });

  it('calls the admin routes and checks the envelopes', async () => {
    const node = {
      nodeId: 'n1',
      hostName: 'h1',
      version: '1',
      roles: ['api'],
      startedAt: 't',
      lastSeenAt: 't',
    };
    const channel = {
      id: 'C1',
      teamId: 'T1',
      visibility: 'private',
      memberCount: 2,
      isMember: false,
      title: 'Özel',
      general: false,
      archived: false,
    };
    const source = {
      id: 's1',
      kind: 'ldap',
      name: 'L',
      homeDomain: 'corp.example',
      enabled: true,
      config: {},
      createdAt: 't',
      updatedAt: 't',
    };
    const { fetch, requests } = scripted([
      { status: 200, body: { nodes: [node] } },
      { status: 200, body: { rows: [], nextCursor: null } },
      { status: 200, body: { channels: [channel], nextCursor: 'next' } },
      { status: 200, body: { rev: '9007199254740993' } },
      { status: 200, body: {} },
      { status: 200, body: [source] },
      { status: 204 },
      { status: 202, body: { jobId: 'j1' } },
      { status: 200, body: { names: ['ws.connections', 3] } },
      { status: 200, body: { nodes: {} } },
    ]);
    const admin = createAdminApi({ baseUrl: BASE, fetch });
    expect(await admin.nodes()).toEqual([node]);
    expect(await admin.auditLog({ action: 'session.revoke', limit: 10 })).toEqual({ items: [] });
    const channels = await admin.teamChannels('T1', { cursor: 'c' });
    expect(channels).toEqual({
      items: [{ ...channel, id: 'c1', teamId: 't1' }],
      nextCursor: 'next',
    });
    expect(await admin.removeMessage('c1', 'm1')).toEqual({ rev: 9_007_199_254_740_993n });
    await admin.setChannelArchived('c1', true);
    expect(await admin.identitySources()).toEqual([source]);
    await admin.revokeSession('s9');
    expect(await admin.syncIdentitySource('s1')).toEqual({ jobId: 'j1' });
    expect((await rejection(admin.metricNames({}))).reason).toBe('protocol');
    expect((await rejection(admin.searchStatus())).reason).toBe('protocol');
    expect(requests.map((r) => `${r.init.method} ${r.url.slice(BASE.length)}`)).toEqual([
      'GET /api/v1/admin/nodes',
      'GET /api/v1/admin/audit-log?action=session.revoke&limit=10',
      'GET /api/v1/admin/teams/T1/channels?cursor=c',
      'DELETE /api/v1/admin/conversations/c1/messages/m1',
      'PUT /api/v1/admin/channels/c1/archived',
      'GET /api/v1/admin/identity-sources',
      'DELETE /api/v1/admin/sessions/s9',
      'POST /api/v1/admin/identity-sources/s1/sync',
      'GET /api/v1/admin/metrics/names',
      'GET /api/v1/admin/search/status',
    ]);
    expect(requests[4]?.init.body).toBe('{"archived":true}');
  });
});

describe('the one gate (P19 g)', () => {
  it('ChatClient refuses the M3 modules locally before a Welcome announced level 3', async () => {
    const { fetch, requests } = scripted([]);
    const client = createChatClient({
      endpoints: ['ws://n1.corp.example/ws'],
      baseUrl: BASE,
      fetch,
      getToken: () => Promise.resolve('t'),
      deviceId: '5a3c9e2b-1f44-4c8a-9d21-7e6b0f1a2c33',
      userId: '0190f0a1-0000-7000-8000-000000000001',
      client: { platform: 'web', appVersion: '0.1.0', os: 'test', locale: 'tr-TR' },
      storage: new MemoryStorage(),
      supportedFeatureLevel: 3,
    });
    const refusals = await Promise.all([
      client.teamsApi.list().catch((e: unknown) => e),
      client.directoryApi.search('a').catch((e: unknown) => e),
      client.searchApi.search({ q: 'a' }).catch((e: unknown) => e),
      client.api.thread('c', 'r').catch((e: unknown) => e),
    ]);
    expect(refusals.every(isYankiFeatureLevelError)).toBe(true);
    expect(requests).toEqual([]);
  });
});
