import { mkdtempSync, mkdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import {
  findFixturesRoot,
  loadFlowFixtures,
  auditDigest,
  auditDigestText,
  matchFlow,
  parseFlowFixture,
  referenceFlowTarget,
  runFlow,
  seedAuditRows,
  substitute,
} from '../src/index.js';
import type { FlowSeed, FlowValues } from '../src/index.js';

/**
 * The v2 parser rejects what a runner could only misread, and the runner fails loudly on the
 * mismatches a fixture exists to catch. Without these the "every flow passes" suite could pass
 * because nothing is compared.
 */
let dir: string;

beforeEach(() => {
  dir = mkdtempSync(join(tmpdir(), 'yanki-flows-'));
});

afterEach(() => {
  rmSync(dir, { recursive: true, force: true });
});

function write(name: string, body: unknown): string {
  const file = join(dir, `${name}.json`);
  writeFileSync(file, JSON.stringify(body));
  return file;
}

const base = {
  format: 2,
  description: 'test',
  seed: {
    users: ['alice', 'bob'],
    conversations: [
      {
        name: 'c1',
        type: 'group',
        owner: 'alice',
        members: ['alice', 'bob'],
        messages: [{ sender: 'alice', count: 2 }],
      },
    ],
  },
};

const hello = (actor: string): unknown[] => [
  {
    actor,
    dir: 'c2s',
    json: {
      rid: '0190f0a1-0000-7000-8000-000000000001',
      hello: { protoVersion: 1, token: `{{token:${actor}}}` },
    },
  },
  { actor, dir: 's2c', json: { id: '…', welcome: { userId: `{{user:${actor}}}` } } },
];

describe('v2 flow parser', () => {
  it('normalises the nine v1 fixtures into single-actor flows', () => {
    const flows = loadFlowFixtures(findFixturesRoot()).filter((f) => f.format === 1);
    expect(flows.map((f) => f.name)).toEqual([
      'already_authenticated',
      'bad_version',
      'bye',
      'handshake_ok',
      'hello_required',
      'ping_pong',
      'reconnect_on_drain',
      'session_revoked',
      'unauthenticated',
    ]);
    const drain = flows.find((f) => f.name === 'reconnect_on_drain');
    expect(drain?.steps.at(-1)).toEqual({ dir: 's2c', actor: 'client', close: { code: 1001 } });
    expect(flows.find((f) => f.name === 'bad_version')?.clientActor).toBeUndefined();
    expect(flows.find((f) => f.name === 'handshake_ok')?.clientActor).toBe('client');
  });

  it.each([
    ['an unknown actor', { ...base, steps: [{ actor: 'zed', dir: 'barrier' }] }, /unknown actor/],
    [
      'an unknown placeholder',
      { ...base, steps: [{ actor: 'alice', dir: 'c2s', json: { x: '{{nope:1}}' } }] },
      /unknown placeholder/,
    ],
    [
      'a ref before its bind',
      { ...base, steps: [{ actor: 'alice', dir: 'c2s', json: { x: '{{ref:m}}' } }] },
      /before its bind/,
    ],
    [
      'an unseeded message',
      { ...base, steps: [{ actor: 'alice', dir: 'c2s', json: { x: '{{msg:c1:3}}' } }] },
      /not a seeded message/,
    ],
    [
      'a matcher token in a sent frame',
      { ...base, steps: [{ actor: 'alice', dir: 'c2s', json: { x: '{{absent}}' } }] },
      /only appear in an expectation/,
    ],
    [
      'an unknown conversation key',
      { ...base, steps: [{ actor: 'alice', dir: 'c2s', json: { since: { '{{conv:zz}}': '0' } } }] },
      /unknown conversation/,
    ],
    [
      'two s2c forms',
      { ...base, steps: [{ actor: 'alice', dir: 's2c', json: {}, close: { code: 1000 } }] },
      /exactly one/,
    ],
    [
      'an unknown limit',
      { ...base, limits: { nope: 1 }, steps: [{ actor: 'alice', dir: 'barrier' }] },
      /unknown limit/,
    ],
    [
      'a dm with three members',
      {
        ...base,
        seed: {
          users: ['a', 'b', 'c'],
          conversations: [{ name: 'd', type: 'dm', members: ['a', 'b', 'c'] }],
        },
        steps: [{ actor: 'a', dir: 'barrier' }],
      },
      /exactly two/,
    ],
    ['a missing format', { description: 'x', steps: [] }, /"format" must be 2/],
    [
      'a negative featureLevel',
      { ...base, featureLevel: -1, steps: [{ actor: 'alice', dir: 'barrier' }] },
      /featureLevel/,
    ],
    [
      'a team without its General channel',
      {
        ...base,
        seed: { ...base.seed, teams: [{ name: 't', members: [{ user: 'alice', role: 'owner' }] }] },
        steps: [{ actor: 'alice', dir: 'barrier' }],
      },
      /General/,
    ],
    [
      'a team without an owner',
      {
        ...base,
        seed: { ...base.seed, teams: [{ name: 't', members: ['alice'] }] },
        steps: [{ actor: 'alice', dir: 'barrier' }],
      },
      /owner/,
    ],
    [
      'an unknown team placeholder',
      { ...base, steps: [{ actor: 'alice', dir: 'c2s', json: { x: '{{team:zz}}' } }] },
      /unknown team/,
    ],
    [
      '{{exact}} in a sent frame',
      { ...base, steps: [{ actor: 'alice', dir: 'c2s', json: { '{{exact}}': true } }] },
      /only appear in an expectation/,
    ],
    [
      'a client-expect with both quiet and view',
      {
        ...base,
        clientActor: 'alice',
        steps: [
          {
            actor: 'alice',
            dir: 'client-expect',
            quiet: true,
            view: { conversation: 'c1', expect: {} },
          },
        ],
      },
      /exactly one/,
    ],
    [
      'a client-action of another actor',
      {
        ...base,
        clientActor: 'alice',
        steps: [{ actor: 'bob', dir: 'client-action', json: { sendMessage: {} } }],
      },
      /belongs to the clientActor/,
    ],
    [
      'a reply to a reply',
      {
        ...base,
        seed: {
          users: ['alice', 'bob'],
          conversations: [
            {
              name: 'c1',
              type: 'group',
              owner: 'alice',
              members: ['alice', 'bob'],
              messages: [
                { sender: 'alice', count: 1 },
                { sender: 'bob', count: 1, parent: 1 },
                { sender: 'bob', count: 1, parent: 2 },
              ],
            },
          ],
        },
        steps: [{ actor: 'alice', dir: 'barrier' }],
      },
      /parent/,
    ],
    [
      'a fractional ageSeconds',
      {
        ...base,
        seed: {
          users: ['alice', 'bob'],
          conversations: [
            {
              name: 'c1',
              type: 'group',
              owner: 'alice',
              members: ['alice', 'bob'],
              messages: [{ sender: 'alice', count: 1, ageSeconds: 1.5 }],
            },
          ],
        },
        steps: [{ actor: 'alice', dir: 'barrier' }],
      },
      /ageSeconds/,
    ],
    [
      'a client-action with two bodies',
      {
        ...base,
        clientActor: 'alice',
        steps: [
          { actor: 'alice', dir: 'client-action', json: { sendMessage: {}, editMessage: {} } },
        ],
      },
      /exactly one ClientFrame body/,
    ],
    [
      'a client-action without a body',
      {
        ...base,
        clientActor: 'alice',
        steps: [{ actor: 'alice', dir: 'client-action', json: {} }],
      },
      /exactly one ClientFrame body/,
    ],
    [
      'a fractional burst',
      { ...base, limits: { userManageBurst: 1.5 }, steps: [{ actor: 'alice', dir: 'barrier' }] },
      /must be an integer/,
    ],
    [
      '{{audit}} in a sent frame',
      { ...base, steps: [{ actor: 'alice', dir: 'c2s', json: { x: '{{audit:c1:alice:1:2}}' } }] },
      /only appear in an expectation/,
    ],
    [
      '{{audit}} for a non-member',
      {
        ...base,
        seed: { ...base.seed, users: ['alice', 'bob', 'carol'] },
        steps: [{ actor: 'alice', dir: 's2c', json: { x: '{{audit:c1:carol:1:2}}' } }],
      },
      /not a member/,
    ],
    [
      '{{audit}} with fromSeq above toSeq',
      { ...base, steps: [{ actor: 'alice', dir: 's2c', json: { x: '{{audit:c1:alice:3:2}}' } }] },
      /fromSeq <= toSeq/,
    ],
    [
      '{{audit}} of an unknown conversation',
      { ...base, steps: [{ actor: 'alice', dir: 's2c', json: { x: '{{audit:zz:alice:1:2}}' } }] },
      /unknown conversation/,
    ],
  ])('rejects %s', (_label, body, error) => {
    expect(() => parseFlowFixture(write('bad', body))).toThrow(error);
  });

  it('reads featureLevel, ageSeconds 0, the management knobs and real rates', () => {
    const plain = parseFlowFixture(
      write('m2', { ...base, steps: [{ actor: 'alice', dir: 'barrier' }] }),
    );
    expect(plain.featureLevel).toBe(0);
    const flow = parseFlowFixture(
      write('m3', {
        ...base,
        featureLevel: 3,
        limits: { userManageBurst: 1, userManagePerMinute: 0.5, userReactionPerSecond: 0.001 },
        seed: {
          users: ['alice', 'bob'],
          conversations: [
            {
              name: 'c1',
              type: 'group',
              owner: 'alice',
              members: ['alice', 'bob'],
              messages: [{ sender: 'alice', count: 2, ageSeconds: 0 }],
            },
          ],
        },
        steps: [{ actor: 'alice', dir: 's2c', json: { digest: '{{audit:c1:bob:1:9}}' } }],
      }),
    );
    expect(flow.featureLevel).toBe(3);
    expect(flow.limits).toEqual({
      userManageBurst: 1,
      userManagePerMinute: 0.5,
      userReactionPerSecond: 0.001,
    });
    expect(flow.seed.conversations[0]?.messages[0]?.ageSeconds).toBe(0);
  });

  it('reads the M4 http forms and scan-settle, and refuses their misuse', () => {
    const put = { method: 'PUT', path: '/x', headers: { 'content-digest': 'sha-256=:x:' } };
    const flow = parseFlowFixture(
      write('m4', {
        ...base,
        featureLevel: 4,
        steps: [
          {
            actor: 'alice',
            dir: 'http',
            request: { ...put, body: { text: 'hello' } },
            response: { status: 204 },
          },
          { dir: 'server-action', action: 'scan-settle', verdict: 'harmful' },
          {
            actor: 'alice',
            dir: 'http',
            request: { method: 'GET', path: '/x', headers: { range: 'bytes=0-1' } },
            response: { status: 206, text: 'he' },
          },
        ],
      }),
    );
    expect(flow.steps[0]).toMatchObject({ request: { ...put, body: { text: 'hello' } } });
    expect(flow.steps[1]).toEqual({
      dir: 'server-action',
      action: 'scan-settle',
      verdict: 'harmful',
    });
    expect(flow.steps[2]).toMatchObject({ response: { status: 206, text: 'he' } });

    const http = (request: object, response: object = { status: 200 }): object => ({
      ...base,
      steps: [
        {
          actor: 'alice',
          dir: 'http',
          request: { method: 'PUT', path: '/x', ...request },
          response,
        },
      ],
    });
    expect(() => parseFlowFixture(write('b1', http({ json: {}, body: { text: 'a' } })))).toThrow(
      /not both/,
    );
    expect(() => parseFlowFixture(write('b2', http({ body: { bytes: 'a' } })))).toThrow(/"text"/);
    expect(() => parseFlowFixture(write('b3', http({ headers: { Range: 'x' } })))).toThrow(
      /lower case/,
    );
    expect(() =>
      parseFlowFixture(write('b4', http({}, { status: 200, json: {}, text: 'a' }))),
    ).toThrow(/not both/);
    const action = (step: object): object => ({
      ...base,
      steps: [{ dir: 'server-action', ...step }],
    });
    expect(() =>
      parseFlowFixture(write('b5', action({ action: 'scan-settle', verdict: 'maybe' }))),
    ).toThrow(/"verdict" must be/);
    expect(() =>
      parseFlowFixture(write('b6', action({ action: 'drain', verdict: 'clean' }))),
    ).toThrow(/belongs to scan-settle/);
    expect(() =>
      parseFlowFixture(
        write('b7', action({ action: 'file-policy', unscannedDownloadAllowed: 'yes' })),
      ),
    ).toThrow(/file-policy needs/);
    expect(() =>
      parseFlowFixture(
        write('b8', action({ action: 'scan-settle', unscannedDownloadAllowed: true })),
      ),
    ).toThrow(/belongs to file-policy/);
  });

  it('reads the M5 server actions and knobs, and refuses their misuse', () => {
    const flow = parseFlowFixture(
      write('m5', {
        ...base,
        featureLevel: 5,
        limits: { ringMaxMembers: 2, userCallStartPerMinute: 0.5, webPushEnabled: 1 },
        steps: [
          {
            actor: 'alice',
            dir: 'http',
            request: { method: 'POST', path: '/api/v1/meetings', json: {} },
            response: { status: 201, json: { call: { id: '{{bind:call}}' } } },
          },
          {
            dir: 'server-action',
            action: 'media-event',
            event: 'participant-left',
            call: '{{ref:call}}',
            user: 'alice',
          },
          { dir: 'server-action', action: 'ring-expire' },
          {
            dir: 'server-action',
            action: 'media-event',
            event: 'room-finished',
            call: '{{ref:call}}',
          },
        ],
      }),
    );
    expect(flow.limits).toEqual({
      ringMaxMembers: 2,
      userCallStartPerMinute: 0.5,
      webPushEnabled: 1,
    });
    expect(flow.steps[1]).toEqual({
      dir: 'server-action',
      action: 'media-event',
      event: 'participant-left',
      call: '{{ref:call}}',
      user: 'alice',
    });
    expect(flow.steps[2]).toEqual({ dir: 'server-action', action: 'ring-expire' });

    const action = (step: object, limits: object = {}): object => ({
      ...base,
      limits,
      steps: [{ dir: 'server-action', ...step }],
    });
    expect(() => parseFlowFixture(write('c1', action({ action: 'drain', call: 'x' })))).toThrow(
      /belongs to ring-expire and media-event/,
    );
    expect(() =>
      parseFlowFixture(write('c2', action({ action: 'media-event', call: 'x', event: 'boom' }))),
    ).toThrow(/media-event needs "event"/);
    expect(() =>
      parseFlowFixture(
        write('c3', action({ action: 'media-event', call: 'x', event: 'participant-joined' })),
      ),
    ).toThrow(/needs "user"/);
    expect(() =>
      parseFlowFixture(
        write(
          'c4',
          action({ action: 'media-event', call: 'x', event: 'room-finished', user: 'alice' }),
        ),
      ),
    ).toThrow(/takes no "user"/);
    expect(() =>
      parseFlowFixture(write('c5', action({ action: 'ring-expire', call: '{{ref:c}}' }))),
    ).toThrow(/before its bind/);
    expect(() =>
      parseFlowFixture(write('c6', action({ action: 'drain' }, { webPushEnabled: 2 }))),
    ).toThrow(/written only as 1/);
  });

  it('reads v1 and v2 directories side by side', () => {
    mkdirSync(join(dir, 'ws'));
    mkdirSync(join(dir, 'chat'));
    writeFileSync(
      join(dir, 'ws', 'one.json'),
      JSON.stringify({ description: 'v1', frames: [{ dir: 'c2s', json: { ping: { ts: '1' } } }] }),
    );
    writeFileSync(
      join(dir, 'chat', 'two.json'),
      JSON.stringify({ ...base, steps: [{ actor: 'alice', dir: 'barrier' }] }),
    );
    expect(loadFlowFixtures(dir).map((f) => `${f.format.toString()}:${f.name}`)).toEqual([
      '1:one',
      '2:two',
    ]);
  });
});

describe('flow matcher', () => {
  const values = (): FlowValues => ({
    users: new Map([['alice', 'u-a']]),
    teams: new Map([['t', 't-1']]),
    conversations: new Map(),
    messages: new Map([['c1:1', 'm-1']]),
    tokens: new Map(),
    bound: new Map(),
  });

  it('binds on first use and compares afterwards', () => {
    const v = values();
    expect(matchFlow({ id: '{{bind:x}}' }, { id: 'abc' }, v)).toBeNull();
    expect(matchFlow({ id: '{{bind:x}}' }, { id: 'abc' }, v)).toBeNull();
    expect(matchFlow({ id: '{{ref:x}}' }, { id: 'abd' }, v)).toMatch(/expected "abc"/);
  });

  it('leaves no binding behind when the match fails', () => {
    const v = values();
    expect(matchFlow({ a: '{{bind:x}}', b: 1 }, { a: 'kept?', b: 2 }, v)).not.toBeNull();
    expect(v.bound.has('x')).toBe(false);
  });

  it('treats {{absent}} and unordered arrays as documented', () => {
    const v = values();
    expect(matchFlow({ a: '{{absent}}' }, { b: 1 }, v)).toBeNull();
    expect(matchFlow({ a: '{{absent}}' }, { a: 0 }, v)).not.toBeNull();
    expect(matchFlow(['{{unordered}}', '{{user:alice}}', 'b'], ['b', 'u-a'], v)).toBeNull();
    expect(matchFlow(['{{unordered}}', 'a', 'a'], ['a', 'b'], v)).not.toBeNull();
  });

  it('computes {{audit}} from the seed: seed revs, visibility, deleted rows', () => {
    const seed: FlowSeed = {
      users: ['alice', 'bob'],
      userInfo: {},
      teams: [],
      conversations: [
        {
          name: 'c1',
          type: 'group',
          owner: 'alice',
          members: [{ user: 'alice' }, { user: 'bob', visibleFromSeq: 2 }],
          messages: [{ sender: 'alice', count: 3 }],
          deleted: [3],
          lastRead: {},
          reactions: [{ seq: 2, user: 'alice', emoji: '👍' }],
          edits: [{ seq: 2, body: 'x' }],
        },
      ],
    };
    const ids = new Map([
      ['c1:1', '0190F0A1-0000-7000-8000-A00000000001'],
      ['c1:2', '0190f0a1-0000-7000-8000-a00000000002'],
      ['c1:3', '0190f0a1-0000-7000-8000-a00000000003'],
    ]);
    const rows = seedAuditRows(seed, ids, 'c1', 'bob', 1, 10);
    expect(auditDigestText(rows)).toBe(
      '2:0190f0a1-0000-7000-8000-a00000000002:2\n3:0190f0a1-0000-7000-8000-a00000000003:3\n',
    );
    const v = { ...values(), messages: ids, seed };
    expect(substitute('{{audit:c1:bob:1:10}}', v)).toBe(auditDigest(rows));
    expect(auditDigestText(seedAuditRows(seed, ids, 'c1', 'alice', 1, 1))).toBe(
      '1:0190f0a1-0000-7000-8000-a00000000001:0\n',
    );
  });

  it('fills producer placeholders in keys and honours {{exact}}', () => {
    const v = values();
    expect(matchFlow({ '{{msg:c1:1}}': ['x'] }, { 'm-1': ['x'] }, v)).toBeNull();
    expect(matchFlow({ id: '{{team:t}}' }, { id: 't-1' }, v)).toBeNull();
    expect(matchFlow({ '{{exact}}': true, a: 1 }, { a: 1, b: null }, v)).toBeNull();
    expect(matchFlow({ '{{exact}}': true, a: 1 }, { a: 1, b: 2 }, v)).toMatch(/unexpected keys b/);
    expect(matchFlow({ '{{exact}}': true }, {}, v)).toBeNull();
    expect(matchFlow({ '{{exact}}': true }, { a: 0 }, v)).not.toBeNull();
  });
});

describe('flow runner failures', () => {
  it('fails when the server sends a frame the flow does not expect before a barrier', async () => {
    const file = write('extra', {
      ...base,
      steps: [
        ...hello('alice'),
        ...hello('bob'),
        {
          actor: 'alice',
          dir: 'c2s',
          json: {
            rid: '0190f0a1-0000-7000-8000-000000000002',
            sendMessage: {
              conversationId: '{{conv:c1}}',
              clientMsgId: '0190f0a1-0000-7000-8000-000000000003',
              body: 'x',
            },
          },
        },
        { actor: 'bob', dir: 'barrier' },
      ],
    });
    await expect(runFlow(parseFlowFixture(file), referenceFlowTarget())).rejects.toThrow(
      /before the barrier/,
    );
  });

  it('fails on a wrong error code and on a wrong HTTP status', async () => {
    const wrongCode = write('code', {
      ...base,
      steps: [
        ...hello('alice'),
        {
          actor: 'alice',
          dir: 'c2s',
          json: {
            rid: '0190f0a1-0000-7000-8000-000000000002',
            markRead: { conversationId: '0190f0a1-0000-7000-8000-0000000000ff', seq: '1' },
          },
        },
        { actor: 'alice', dir: 's2c', json: { id: '…', error: { code: 'ERROR_CODE_FORBIDDEN' } } },
      ],
    });
    await expect(runFlow(parseFlowFixture(wrongCode), referenceFlowTarget())).rejects.toThrow(
      /ERROR_CODE_NOT_FOUND/,
    );
    const wrongStatus = write('status', {
      ...base,
      steps: [
        {
          actor: 'alice',
          dir: 'http',
          request: { method: 'GET', path: '/api/v1/conversations/{{conv:c1}}/members' },
          response: { status: 404 },
        },
      ],
    });
    await expect(runFlow(parseFlowFixture(wrongStatus), referenceFlowTarget())).rejects.toThrow(
      /expected HTTP 404, got 200/,
    );
  });

  it('rejects a c2s frame that is not a valid ClientFrame', async () => {
    const file = write('typo', {
      ...base,
      steps: [{ actor: 'alice', dir: 'c2s', json: { rid: 'r', sendMesage: {} } }],
    });
    await expect(runFlow(parseFlowFixture(file), referenceFlowTarget())).rejects.toThrow(
      /not a valid ClientFrame/,
    );
  });
});
