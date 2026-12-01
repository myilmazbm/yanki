// Flow B11 (flows.md): membership changes on the screens, each compared with the server: a member
// leaves a channel, the owner makes a member an owner, the administrator removes that owner in the
// panel (audit log row), and the team's last owner is told before leaving what happens to the
// ownership, which then passes to the member who joined first (team and channel).
import { randomUUID } from 'node:crypto';
import type { Page } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import type { Person } from './fixtures.ts';
import { textsOf } from './chat.ts';
import { ADMIN, PEOPLE_R } from './people.ts';
import { openTeam, teamTab } from './teams.ts';
import type { Texts } from './text.ts';

type Roles = Record<string, string>;

async function teamRoles(reader: Person, teamId: string): Promise<Roles> {
  const read = await reader.api.get<{ members: { userId: string; role: string }[] }>(
    `/api/v1/teams/${teamId}/members?limit=100`,
  );
  return Object.fromEntries(read.members.map((member) => [member.userId, member.role]));
}

async function conversationRoles(reader: Person, conversationId: string): Promise<Roles> {
  const read = await reader.api.get<{ members: { userId: string; role: string }[] }>(
    `/api/v1/conversations/${conversationId}/members`,
  );
  return Object.fromEntries(read.members.map((member) => [member.userId, member.role]));
}

/** The confirmation dialog named `title`: its `button` confirms; the dialog closes. */
async function confirmIn(page: Page, title: string, button: string): Promise<void> {
  const dialog = page.getByRole('dialog', { name: title });
  await dialog.getByRole('button', { name: button }).click();
  await expect(dialog).toBeHidden();
}

function adminTable(page: Page, caption: string) {
  return page.getByRole('table', { name: caption });
}

async function adminScreen(page: Page, t: Texts, name: Parameters<Texts['admin']>[0]) {
  await page
    .getByRole('navigation', { name: t.admin('panelNav') })
    .getByRole('button', { name: t.admin(name) })
    .click();
}

test('membership: leave a channel, make an owner, removed by the administrator, last owner leaves', async ({
  person,
}) => {
  const [ownerOrdinal, firstOrdinal, secondOrdinal, thirdOrdinal] = PEOPLE_R.membership;
  const ada = await person(ownerOrdinal);
  const [bora, cem, deniz] = await Promise.all([
    person(firstOrdinal),
    person(secondOrdinal),
    person(thirdOrdinal),
  ]);
  const admin = await person(ADMIN);
  const t = textsOf(ada);

  // Ada's team; Bora, Cem and Deniz join in this order; a public channel all four are in.
  const team = 'Kuzey Ekibi';
  const created = await ada.api.post<{ team: { id: string }; general: { id: string } }>(
    '/api/v1/teams',
    { requestId: randomUUID(), name: team },
  );
  const teamId = created.team.id;
  const general = created.general.id;
  for (const member of [bora, cem, deniz])
    await ada.api.post(`/api/v1/teams/${teamId}/members`, { userIds: [member.userId] });
  const channel = (
    await ada.api.post<{ conversation: { id: string } }>(`/api/v1/teams/${teamId}/channels`, {
      requestId: randomUUID(),
      title: 'proje',
      visibility: 'public',
    })
  ).conversation.id;
  for (const member of [bora, cem, deniz])
    await member.api.post(`/api/v1/channels/${channel}/join`, {});
  expect(await teamRoles(ada, teamId)).toEqual({
    [ada.userId]: 'owner',
    [bora.userId]: 'member',
    [cem.userId]: 'member',
    [deniz.userId]: 'member',
  });

  // Deniz leaves the channel from its details, after a confirmation; stays in the team.
  // The team page's button: the tree on the left offers the same details once it lists the channel.
  await openTeam(deniz.page, t, team);
  await deniz.page
    .getByRole('main')
    .getByRole('button', { name: t.teams('channelSettings', { name: 'proje' }) })
    .click();
  await deniz.page
    .getByRole('dialog', { name: t.teams('channelDetailsTitle', { name: 'proje' }) })
    .getByRole('button', { name: t.teams('leaveChannel') })
    .click();
  await confirmIn(
    deniz.page,
    t.teams('leaveChannelTitle', { name: 'proje' }),
    t.teams('leaveChannel'),
  );
  await expect
    .poll(async () => Object.keys(await conversationRoles(ada, channel)).sort())
    .toEqual([ada.userId, bora.userId, cem.userId].sort());
  expect((await teamRoles(ada, teamId))[deniz.userId]).toBe('member');

  // Ada makes Cem an owner on the Members tab.
  await openTeam(ada.page, t, team);
  await teamTab(ada.page, t, 'tabMembers');
  const members = ada.page.getByRole('list', { name: t.teams('membersOf', { name: team }) });
  await members
    .getByRole('button', { name: t.teams('memberActions', { name: cem.displayName }) })
    .click();
  await ada.page.getByRole('menuitem', { name: t.teams('makeOwner') }).click();
  await confirmIn(
    ada.page,
    t.teams('makeOwnerTitle', { name: cem.displayName }),
    t.teams('changeRole'),
  );
  await expect(members.getByRole('listitem').filter({ hasText: cem.displayName })).toContainText(
    t.teams('roleOwner'),
  );
  expect((await teamRoles(ada, teamId))[cem.userId]).toBe('owner');

  // The administrator removes Cem, an owner now, in the panel: out of the team and every channel,
  // and the audit log has it.
  const { page } = admin;
  await page.getByRole('link', { name: t.shell('navAdmin') }).click();
  await adminScreen(page, t, 'screen_moderation');
  await adminTable(page, t.admin('teamsHeading'))
    .getByRole('row')
    .filter({ hasText: team })
    .getByRole('button', { name: t.admin('manage') })
    .click();
  const teamMembers = adminTable(page, t.admin('teamMembersHeading'));
  await teamMembers
    .getByRole('row')
    .filter({ hasText: cem.displayName })
    .getByRole('button', { name: t.admin('removeFromTeam') })
    .click();
  await confirmIn(
    page,
    t.admin('removeFromTeamTitle', { person: cem.displayName }),
    t.admin('removeFromTeam'),
  );
  await expect(teamMembers.getByRole('row').filter({ hasText: cem.displayName })).toHaveCount(0);
  expect(await teamRoles(ada, teamId)).toEqual({
    [ada.userId]: 'owner',
    [bora.userId]: 'member',
    [deniz.userId]: 'member',
  });
  for (const conversation of [general, channel])
    expect(Object.keys(await conversationRoles(ada, conversation))).not.toContain(cem.userId);
  const audit = await admin.api.get<{
    rows: { action: string; actorId?: string | null; targetId?: string | null }[];
  }>('/api/v1/admin/audit-log?limit=100');
  const removal = audit.rows.find(
    (row) =>
      row.actorId === admin.userId && row.targetId === teamId && row.action.startsWith('team.'),
  );
  expect(removal, 'the removal is in the audit log').toBeDefined();
  await adminScreen(page, t, 'screen_auditLog');
  await expect(
    adminTable(page, t.admin('auditTitle'))
      .getByRole('row')
      .filter({ hasText: teamId })
      .filter({ hasText: removal?.action ?? '-' }),
  ).not.toHaveCount(0);

  // Ada, the last owner again, is told before leaving where the ownership goes, then leaves:
  // Bora, who joined first, owns the team and Ada's channel; Deniz stays a member.
  await ada.page.reload();
  await ada.page.getByRole('button', { name: t.teams('leaveTeam') }).click();
  const leave = ada.page.getByRole('dialog', { name: t.teams('leaveTeamTitle', { name: team }) });
  await expect(leave).toContainText(t.teams('leaveTeamLastOwner', { name: team }));
  await leave.getByRole('button', { name: t.teams('leaveTeam') }).click();
  await expect(leave).toBeHidden();
  await expect(ada.page).toHaveURL(/\/teams$/);
  expect(await teamRoles(bora, teamId)).toEqual({
    [bora.userId]: 'owner',
    [deniz.userId]: 'member',
  });
  expect(await conversationRoles(bora, channel)).toEqual({ [bora.userId]: 'owner' });
  // Bora's screen says so.
  await openTeam(bora.page, t, team);
  await expect(
    bora.page.getByRole('heading', { name: team, level: 1 }).locator('..'),
  ).toContainText(t.teams('roleOwner'));
});
