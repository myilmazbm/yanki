import { describe, expect, it } from 'vitest';
import { createAdminApi } from '../src/index.js';
import type { HttpFetch, HttpRequestInitLike } from '../src/index.js';

/**
 * The admin routes P20 added (`docs/admin-api.md`): the member list of a team or of a public
 * channel and the paged loss audit report, against answers written from the generated types.
 */

const BASE = 'https://yanki.corp.example';
const TEAM = '0190f0a1-0000-7000-8000-00000000000a';
const CHANNEL = '0190f0a1-0000-7000-8000-00000000000c';
const USER = '0190f0a1-0000-7000-8000-00000000000b';

function scripted(answers: { status: number; body?: unknown }[]): {
  fetch: HttpFetch;
  urls: string[];
} {
  const urls: string[] = [];
  const fetch: HttpFetch = (url: string, _init: HttpRequestInitLike) => {
    urls.push(url);
    const answer = answers.shift();
    if (answer === undefined) return Promise.reject(new TypeError('network down'));
    return Promise.resolve({
      status: answer.status,
      ok: answer.status >= 200 && answer.status < 300,
      headers: { get: () => null },
      text: () => Promise.resolve(answer.body === undefined ? '' : JSON.stringify(answer.body)),
      json: () => Promise.resolve(answer.body),
    });
  };
  return { fetch, urls };
}

describe('AdminApi: member list and paged loss audit', () => {
  it('reads a team, then a public channel, page by page; a private channel is 403', async () => {
    const { fetch, urls } = scripted([
      { status: 200, body: { members: [{ userId: USER, role: 'owner' }], nextCursor: 'm1' } },
      { status: 200, body: { members: [{ userId: USER, role: 'admin' }] } },
      { status: 403, body: { title: 'Forbidden', status: 403 } },
    ]);
    const admin = createAdminApi({ baseUrl: BASE, fetch });

    expect(await admin.members(TEAM, { limit: 1 })).toEqual({
      items: [{ userId: USER, role: 'owner' }],
      nextCursor: 'm1',
    });
    expect(await admin.members(TEAM, { channelId: CHANNEL, cursor: 'm1' })).toEqual({
      items: [{ userId: USER, role: 'admin' }],
    });
    await expect(admin.members(TEAM, { channelId: CHANNEL })).rejects.toMatchObject({
      status: 403,
    });
    expect(urls).toEqual([
      `${BASE}/api/v1/admin/teams/${TEAM}/members?limit=1`,
      `${BASE}/api/v1/admin/teams/${TEAM}/members?channelId=${CHANNEL}&cursor=m1`,
      `${BASE}/api/v1/admin/teams/${TEAM}/members?channelId=${CHANNEL}`,
    ]);
  });

  it('pages the loss audit report of a day with the cursor of the previous answer', async () => {
    const { fetch, urls } = scripted([
      { status: 200, body: { day: '2026-11-30', enabled: true, rows: [], nextCursor: 'l1' } },
      { status: 200, body: { day: '2026-11-30', enabled: true, rows: [] } },
    ]);
    const admin = createAdminApi({ baseUrl: BASE, fetch });

    const first = await admin.lossAudit('2026-11-30', { limit: 1 });
    expect(first.nextCursor).toBe('l1');
    const second = await admin.lossAudit('2026-11-30', { cursor: first.nextCursor ?? 'none' });
    expect(second.nextCursor).toBeUndefined();
    expect(urls).toEqual([
      `${BASE}/api/v1/admin/loss-audit?day=2026-11-30&limit=1`,
      `${BASE}/api/v1/admin/loss-audit?day=2026-11-30&cursor=l1`,
    ]);
  });
});
