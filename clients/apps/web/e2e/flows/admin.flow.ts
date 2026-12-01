// Flow B8 (flows.md): the organisation administrator opens the admin panel (a lazy part) and finds
// real data in it: the node, the search index, the teams; archives a channel after a confirmation
// and finds it in the audit log. A private channel shows no topic and its member list is never
// asked for. Someone who is not an administrator has no way in.
import { randomUUID } from 'node:crypto';
import type { Page, Request } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import { composer, textsOf } from './chat.ts';
import { ADMIN, PEOPLE_B } from './people.ts';
import type { Texts } from './text.ts';

function table(page: Page, caption: string) {
  return page.getByRole('table', { name: caption });
}

async function screen(page: Page, t: Texts, name: Parameters<Texts['admin']>[0]) {
  await page
    .getByRole('navigation', { name: t.admin('panelNav') })
    .getByRole('button', { name: t.admin(name) })
    .click();
}

test('admin panel: real data, a confirmed archive in the audit log, closed to others', async ({
  person,
}) => {
  const [ownerOrdinal, memberOrdinal] = PEOPLE_B.admin;
  const ada = await person(ownerOrdinal);
  const can = await person(memberOrdinal);
  const admin = await person(ADMIN);
  const t = textsOf(admin);

  // Ada's team with an open and a private channel (through the API; the screens are B1's).
  const team = 'Doğu Ekibi';
  const created = await ada.api.post<{ team: { id: string } }>('/api/v1/teams', {
    requestId: randomUUID(),
    name: team,
  });
  const teamId = created.team.id;
  await ada.api.post(`/api/v1/teams/${teamId}/members`, { userIds: [can.userId] });
  const channel = (title: string, visibility: string, topic: string) =>
    ada.api.post<{ conversation: { id: string } }>(`/api/v1/teams/${teamId}/channels`, {
      requestId: randomUUID(),
      title,
      visibility,
      topic,
    });
  const open = (await channel('açık oda', 'public', 'herkese açık konu')).conversation.id;
  await channel('kapalı oda', 'private', 'gizli konu');
  await can.api.post(`/api/v1/channels/${open}/join`, {});

  // Not an administrator: no rail entry, and the address says "not found".
  await expect(can.page.getByRole('link', { name: t.shell('navAdmin') })).toHaveCount(0);
  await can.page.goto('/admin');
  await expect(can.page.getByText(t.shell('notFound'))).toBeVisible();

  // The administrator: the panel loads (its own part) with the node and the search index.
  const { page } = admin;
  const asked: string[] = [];
  page.on('request', (request: Request) =>
    asked.push(new URL(request.url()).pathname + new URL(request.url()).search),
  );
  await page.getByRole('link', { name: t.shell('navAdmin') }).click();
  await expect(page.getByRole('navigation', { name: t.admin('panelNav') })).toBeVisible();
  // (The node's own row: the next flow.)
  await screen(page, t, 'screen_searchIndex');
  await expect(table(page, t.admin('searchTitle')).getByRole('row').nth(1)).toBeVisible();

  // Moderation: the team, its channels; the private one without its topic and member list.
  await screen(page, t, 'screen_moderation');
  await table(page, t.admin('teamsHeading'))
    .getByRole('row')
    .filter({ hasText: team })
    .getByRole('button', { name: t.admin('manage') })
    .click();
  const channels = table(page, t.admin('channelsHeading'));
  const closed = channels.getByRole('row').filter({ hasText: 'kapalı oda' });
  await expect(closed).toContainText(t.admin('privateTopicHidden'));
  await expect(page.getByText('gizli konu')).toHaveCount(0);
  await expect(channels.getByRole('row').filter({ hasText: 'açık oda' })).toContainText(
    'herkese açık konu',
  );
  await closed.getByRole('button', { name: t.admin('channelMembers') }).click();
  await expect(page.getByText(t.admin('privateMembersClosed'))).toBeVisible();
  const privateId = (
    await ada.api.get<{ conversations: { id: string; title?: string }[] }>('/api/v1/sync')
  ).conversations.find((row) => row.title === 'kapalı oda')?.id;
  expect(privateId).toBeDefined();
  expect(
    asked.filter((path) => path.includes(privateId ?? '-') && path.includes('members')),
  ).toEqual([]);

  // Archive the open channel: confirmed first, then the members see it, the audit log has it.
  const openRow = channels.getByRole('row').filter({ hasText: 'açık oda' });
  await openRow.getByRole('button', { name: t.admin('archive') }).click();
  const confirm = page.getByRole('dialog', { name: t.admin('archiveTitle', { name: 'açık oda' }) });
  await confirm.getByRole('button', { name: t.admin('archive') }).click();
  await expect(confirm).toBeHidden();
  await expect(openRow).toContainText(t.admin('archived'));
  await can.page.goto(`/chat/${open}`);
  await expect(composer(can.page, t)).toBeDisabled();
  await screen(page, t, 'screen_auditLog');
  await expect(
    table(page, t.admin('auditTitle')).getByRole('row').filter({ hasText: 'conversation.archive' }),
  ).not.toHaveCount(0);
});

test('admin panel: the nodes screen lists the node that serves it', async ({ person }) => {
  // Known defect (reported by m3-quality, step B): the nodes screen reads the mesh membership
  // heartbeat (`cluster_nodes`), which a node writes only with `Yanki:Cluster:Enabled`; a
  // single-node installation (the pilot's, and this rig's) shows "no records". Remove with the fix.
  // The assertion expected to fail is the last one: the table's first data row is never visible.
  test.fail(true, 'single node without the mesh: the nodes screen is empty');
  const admin = await person(ADMIN);
  const t = textsOf(admin);
  await admin.page.getByRole('link', { name: t.shell('navAdmin') }).click();
  await expect(table(admin.page, t.admin('nodesTitle')).getByRole('row').nth(1)).toBeVisible();
});
