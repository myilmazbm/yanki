// Flow B10 (flows.md): the admin panel's screens B8 does not open, against the real node: metrics,
// client error reports, the loss audit, identity sources and their sync, background jobs and
// sessions. Each opens without a problem banner and shows the node's real rows where the rig has
// them (a minute of metrics, a client error this flow causes, the seeded session it then ends
// from the panel) and its plain words where there is nothing (no job). The loss audit is on in the
// rig (its rows: B12). The M5 media and push screens are opened on the test node, the one with a
// media node.
import { randomUUID } from 'node:crypto';
import type { Page } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import type { ServerView } from './fixtures.ts';
import { textsOf } from './chat.ts';
import { ADMIN, PEOPLE_R } from './people.ts';
import type { Texts } from './text.ts';

function table(page: Page, caption: string) {
  return page.getByRole('table', { name: caption });
}

/** Opens a screen from the panel's list; its heading shows and no problem banner (no "retry"). */
async function screen(
  page: Page,
  t: Texts,
  name: Parameters<Texts['admin']>[0],
  heading: Parameters<Texts['admin']>[0],
) {
  await page
    .getByRole('navigation', { name: t.admin('panelNav') })
    .getByRole('button', { name: t.admin(name) })
    .click();
  await expect(page.getByRole('heading', { name: t.admin(heading), level: 2 })).toBeVisible();
  await expect(page.getByText(t.admin('loading'))).toHaveCount(0);
  await expect(page.getByRole('button', { name: t.admin('retry') })).toHaveCount(0);
}

function escaped(text: string): string {
  return text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

/** The last hour up to a minute from now, as the admin API takes it. */
function lastHour(): string {
  const to = Date.now() + 60_000;
  return `from=${new Date(to - 3_660_000).toISOString()}&to=${new Date(to).toISOString()}`;
}

async function metricNames(server: ServerView): Promise<string[]> {
  return (await server.get<{ names: string[] }>(`/api/v1/admin/metrics/names?${lastHour()}`)).names;
}

test('admin screens: metrics, client errors, loss audit, identity sources, jobs, sessions', async ({
  person,
  allowPageErrors,
}) => {
  // The first closed minute of metrics may be up to 70 s after the node started (rig/server.ts).
  test.setTimeout(180_000);
  const probe = `e2e-probe-${randomUUID().slice(0, 8)}`;
  allowPageErrors(new RegExp(probe));
  const eda = await person(PEOPLE_R.adminScreens);
  const admin = await person(ADMIN);
  const t = textsOf(admin);
  const server = admin.api;

  // Eda's app meets an uncaught error whose message carries an address: reported, scrubbed.
  // (Eda has no conversation: the chat section shows, its list is empty.)
  await expect(eda.page.getByRole('region', { name: t.sidebar('listLabel') })).toBeVisible();
  await eda.page.evaluate((text) => {
    setTimeout(() => {
      throw new Error(text);
    }, 0);
  }, `${probe} for eda@corp.example`);
  await expect
    .poll(
      async () =>
        (
          await server.get<{
            errors: { message: string; kind: string; platform: string; userId?: string | null }[];
          }>(`/api/v1/admin/client-errors?${lastHour()}`)
        ).errors
          .filter((error) => error.message.includes(probe))
          .map(({ message, kind, platform, userId }) => ({ message, kind, platform, userId })),
      { timeout: 30_000 },
    )
    .toEqual([
      // As the app scrubbed it: the address is gone.
      {
        message: `Error: ${probe} for <email>`,
        kind: 'unhandled',
        platform: 'web',
        userId: eda.userId,
      },
    ]);

  const { page } = admin;
  await page.getByRole('link', { name: t.shell('navAdmin') }).click();
  await expect(page.getByRole('navigation', { name: t.admin('panelNav') })).toBeVisible();

  // Client errors: Eda's report, by name, with the address removed.
  await screen(page, t, 'screen_clientErrors', 'errorsTitle');
  const report = table(page, t.admin('errorsTitle')).getByRole('row').filter({ hasText: probe });
  await expect(report).toHaveCount(1);
  await expect(report).toContainText(eda.displayName);
  await expect(report).toContainText('unhandled');
  await expect(report).toContainText('<email>');
  await expect(page.getByText('eda@corp.example')).toHaveCount(0);

  // Loss audit: on on this node, said for today's UTC day (the rows: B12).
  await screen(page, t, 'screen_lossAudit', 'lossTitle');
  await expect(
    page.getByText(t.admin('lossEnabled', { day: new Date().toISOString().slice(0, 10) })),
  ).toBeVisible();

  // Jobs: a node without a directory source has none (a directory sync is the only kind).
  expect((await server.get<{ jobs: unknown[] }>('/api/v1/admin/jobs')).jobs).toEqual([]);
  await screen(page, t, 'screen_jobs', 'jobsTitle');
  await expect(page.getByText(t.admin('emptyList'))).toBeVisible();

  // Media and push (M5) on the test node, which carries one media node without a key
  // (rig/global-setup.ts): the node is shown as not healthy by this server's last probe (the probe
  // stops at the missing key; nothing is contacted), with that reason (P47 b); no call is live;
  // push is off and no number is shown; the call jobs' rows on that node are marked as standing.
  const onTest = await person(ADMIN, { node: 'test' });
  const nodesAnswer = await onTest.api.get<{
    nodes: { name: string; healthy: boolean; failure?: string }[];
  }>('/api/v1/admin/media/nodes');
  expect(
    nodesAnswer.nodes.map(({ name, healthy, failure }) => ({ name, healthy, failure })),
  ).toEqual([{ name: 'media-1', healthy: false, failure: 'key_missing' }]);
  expect(await onTest.api.get('/api/v1/admin/media/calls')).toEqual({ calls: [] });
  expect(await onTest.api.get('/api/v1/admin/push')).toMatchObject({ enabled: false });
  const testPage = onTest.page;
  await testPage.getByRole('link', { name: t.shell('navAdmin') }).click();
  await screen(testPage, t, 'screen_mediaNodes', 'mediaNodesTitle');
  await expect(testPage.getByText(t.admin('mediaNodesHint'))).toBeVisible();
  const mediaRow = table(testPage, t.admin('mediaNodesTitle'))
    .getByRole('row')
    .filter({ hasText: 'media-1' });
  await expect(mediaRow).toContainText(t.admin('mediaFailure_key_missing'));
  await expect(testPage.getByText(t.admin('mediaUnhealthyNote'))).toBeVisible();
  await screen(testPage, t, 'screen_liveCalls', 'liveCallsTitle');
  await expect(testPage.getByText(t.admin('liveCallsNone'))).toBeVisible();
  await screen(testPage, t, 'screen_push', 'pushTitle');
  await expect(testPage.getByText(t.admin('pushOff'))).toBeVisible();
  await expect(testPage.getByText(t.admin('pushDevices'), { exact: true })).toHaveCount(0);
  await screen(testPage, t, 'screen_jobs', 'jobsTitle');
  await expect(
    table(testPage, t.admin('jobsTitle')).getByRole('row').filter({ hasText: 'call-reconcile' }),
  ).toContainText(t.admin('jobStanding'));

  // Identity sources: the seed's local source (nothing to sync: no directory behind it), then a
  // disabled directory source (no sync runs, nothing leaves the machine): its row, its sync
  // offered only when enabled; removed again afterwards.
  const seeded = await server.get<{ id: string; kind: string; name: string }[]>(
    '/api/v1/admin/identity-sources',
  );
  expect(seeded.map((entry) => entry.kind)).toEqual(['local']);
  await screen(page, t, 'screen_identitySources', 'sourcesTitle');
  const local = table(page, t.admin('sourcesTitle'))
    .getByRole('row')
    .filter({ hasText: seeded[0]?.name ?? '-' });
  await expect(local).toContainText('local');
  await expect(local.getByRole('cell').nth(3)).toHaveText(t.admin('yes'));
  expect(
    await server.status('POST', `/api/v1/admin/identity-sources/${seeded[0]?.id ?? '-'}/sync`, {}),
  ).toBe(404);
  // (Its "sync now" button: B10b.)
  const source = await server.post<{ id: string }>('/api/v1/admin/identity-sources', {
    kind: 'active-directory',
    name: 'Kuzey dizini',
    homeDomain: 'corp.example',
    enabled: false,
    config: { domain: 'corp.example', baseDn: 'DC=corp,DC=example' },
  });
  try {
    await page.getByRole('button', { name: t.admin('refresh') }).click();
    const row = table(page, t.admin('sourcesTitle')).getByRole('row').filter({
      hasText: 'Kuzey dizini',
    });
    await expect(row).toContainText('active-directory');
    await expect(row).toContainText('corp.example');
    await expect(row.getByRole('cell').nth(3)).toHaveText(t.admin('no'));
    await expect(row.getByRole('button', { name: t.admin('syncNow') })).toBeDisabled();
  } finally {
    expect(await server.status('DELETE', `/api/v1/admin/identity-sources/${source.id}`)).toBe(204);
  }

  // Metrics: the node's first closed minute (polled, not slept for), then its chart.
  await expect
    .poll(async () => (await metricNames(server)).length, { timeout: 100_000, intervals: [2_000] })
    .toBeGreaterThan(0);
  const [first] = await metricNames(server);
  if (first === undefined) throw new Error('no metric');
  const rows = await server.get<{ rows: { nodeId: string }[] }>(
    `/api/v1/admin/metrics?name=${encodeURIComponent(first)}&${lastHour()}`,
  );
  const nodeIds = [...new Set(rows.rows.map((row) => row.nodeId))];
  expect(nodeIds).toHaveLength(1);
  await screen(page, t, 'screen_metrics', 'metricsTitle');
  await expect(page.getByText(t.admin('noSeries'))).toHaveCount(0);
  await expect(page.getByRole('combobox', { name: t.admin('series') })).toHaveValue(first);
  await expect(
    page.getByRole('img', {
      name: new RegExp(`^${escaped(t.admin('chartNode', { node: nodeIds[0] ?? '' }))},`),
    }),
  ).toBeVisible();

  // Sessions: Eda's seeded session, ended from the panel; the server and Eda's app follow.
  const sessions = await server.get<{ id: string }[]>(`/api/v1/admin/users/${eda.userId}/sessions`);
  expect(sessions.map((session) => session.id)).toEqual([eda.sessionId]);
  await screen(page, t, 'screen_sessions', 'sessionsTitle');
  await page.getByRole('combobox', { name: t.admin('sessionsUser') }).fill(eda.displayName);
  await page.getByRole('option', { name: eda.displayName }).click();
  await expect(
    page.getByText(t.admin('sessionsCount', { name: eda.displayName, count: 1 })),
  ).toBeVisible();
  const sessionRows = table(page, t.admin('sessionsTitle')).getByRole('row');
  await expect(sessionRows).toHaveCount(2);
  await sessionRows
    .nth(1)
    .getByRole('button', { name: t.admin('endSession') })
    .click();
  const confirm = page.getByRole('dialog', { name: t.admin('endSessionTitle') });
  await confirm.getByRole('button', { name: t.admin('endSession') }).click();
  await expect(confirm).toBeHidden();
  await expect(
    page.getByText(t.admin('sessionsCount', { name: eda.displayName, count: 0 })),
  ).toBeVisible();
  expect(await server.get<unknown[]>(`/api/v1/admin/users/${eda.userId}/sessions`)).toEqual([]);
  expect(await eda.api.status('GET', '/api/v1/auth/session')).toBe(401);
  await expect(eda.page.getByText(t.auth('sessionRevoked'))).toBeVisible();
});

test('admin screens: no "sync now" for a source without a directory', async ({ person }) => {
  const admin = await person(ADMIN);
  const t = textsOf(admin);
  const { page } = admin;
  await page.getByRole('link', { name: t.shell('navAdmin') }).click();
  await screen(page, t, 'screen_identitySources', 'sourcesTitle');
  const local = table(page, t.admin('sourcesTitle')).getByRole('row').filter({ hasText: 'local' });
  await expect(local).toHaveCount(1);
  await expect(local.getByRole('button', { name: t.admin('syncNow') })).toBeDisabled();
});
