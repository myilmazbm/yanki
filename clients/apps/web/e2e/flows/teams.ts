// What a person does in the Teams section, by role and accessible name.
import { randomUUID } from 'node:crypto';
import type { Locator, Page } from '@playwright/test';
import { expect } from './fixtures.ts';
import type { Person } from './fixtures.ts';
import { composer } from './chat.ts';
import type { Texts } from './text.ts';

/** The rail's Teams entry; no "comes with a server update" banner at feature level 3. */
export async function openTeams(page: Page, t: Texts): Promise<void> {
  await page.getByRole('link', { name: t.shell('navTeams'), exact: true }).click();
  await expect(page.getByRole('heading', { name: t.teams('sectionTitle') })).toBeVisible();
  await expect(page.getByText(t.teams('unavailable'))).toHaveCount(0);
}

/** "Create a team" in the section; returns the team's id (the team page opens). */
export async function createTeam(
  page: Page,
  t: Texts,
  name: string,
  description: string,
): Promise<string> {
  await openTeams(page, t);
  await page.getByRole('button', { name: t.teams('createTeam') }).click();
  const dialog = page.getByRole('dialog', { name: t.teams('createTeamTitle') });
  await dialog.getByRole('textbox', { name: t.teams('teamName') }).fill(name);
  await dialog.getByRole('textbox', { name: t.teams('teamDescription') }).fill(description);
  await dialog.getByRole('button', { name: t.teams('create') }).click();
  await expect(dialog).toBeHidden();
  await expect(page).toHaveURL(/\/teams\/[0-9a-f-]{36}/);
  await expect(page.getByRole('heading', { name, level: 1 })).toBeVisible();
  const match = /\/teams\/([0-9a-f-]{36})/.exec(page.url());
  if (match?.[1] === undefined) throw new Error('no team page');
  return match[1];
}

/** The open team page's view tab (Channels, Members). */
export async function teamTab(page: Page, t: Texts, tab: 'tabChannels' | 'tabMembers') {
  await page
    .getByRole('navigation', { name: t.teams('teamViews') })
    .getByRole('link', { name: t.teams(tab) })
    .click();
}

/** Picks people by name in an "add people" dialog and adds them. */
export async function addPeople(dialog: Locator, t: Texts, names: readonly string[]) {
  const field = dialog.getByRole('combobox', { name: t.teams('findPeople') });
  for (const name of names) {
    await field.fill(name);
    await dialog.getByRole('option', { name }).click();
  }
  await dialog.getByRole('button', { name: t.teams('add') }).click();
  await expect(dialog).toBeHidden();
}

/** On the open team page: adds people to the team (Members tab). */
export async function addToTeam(page: Page, t: Texts, team: string, names: readonly string[]) {
  await teamTab(page, t, 'tabMembers');
  await page.getByRole('button', { name: t.teams('addMembers') }).click();
  await addPeople(
    page.getByRole('dialog', { name: t.teams('addTeamMembersTitle', { name: team }) }),
    t,
    names,
  );
  const members = page.getByRole('list', { name: t.teams('membersOf', { name: team }) });
  for (const name of names) await expect(members.getByText(name)).toBeVisible();
}

/** On the open team page: creates a channel; the channel opens in the section; returns its id. */
export async function createChannel(
  page: Page,
  t: Texts,
  channel: { name: string; topic: string; visibility: 'public' | 'private' },
): Promise<string> {
  await teamTab(page, t, 'tabChannels');
  await page.getByRole('button', { name: t.teams('createChannel') }).click();
  const dialog = page.getByRole('dialog', { name: t.teams('createChannelTitle') });
  await dialog.getByRole('textbox', { name: t.teams('channelName') }).fill(channel.name);
  await dialog.getByRole('textbox', { name: t.teams('channelTopic') }).fill(channel.topic);
  await dialog.getByRole('radio', { name: t.teams(channel.visibility) }).check();
  await dialog.getByRole('button', { name: t.teams('create') }).click();
  // A channel opened from the teams section keeps the team tree beside it.
  await expect(page).toHaveURL(/\/teams\/channel\/[0-9a-f-]{36}/);
  await expect(composer(page, t)).toBeEnabled();
  const match = /\/teams\/channel\/([0-9a-f-]{36})/.exec(page.url());
  if (match?.[1] === undefined) throw new Error('no channel open');
  return match[1];
}

/** The channel rows of a team page (Channels tab). */
export function teamChannels(page: Page, t: Texts, team: string): Locator {
  return page.getByRole('list', { name: t.teams('channelsOf', { name: team }) });
}

/** Opens a team's page from the section's tree. */
export async function openTeam(page: Page, t: Texts, team: string): Promise<void> {
  await openTeams(page, t);
  await page
    .getByRole('list', { name: t.teams('teamsList') })
    .getByRole('link', { name: team, exact: true })
    .click();
  await expect(page.getByRole('heading', { name: team, level: 1 })).toBeVisible();
}

/**
 * A team of `owner` with `members` and a channel all of them are in, made through the API (the
 * screens that make them are B1's and B2's); returns the channel's id.
 */
export async function channelByApi(
  owner: Person,
  members: readonly Person[],
  team: string,
  channel: string,
): Promise<string> {
  const created = await owner.api.post<{ team: { id: string } }>('/api/v1/teams', {
    requestId: randomUUID(),
    name: team,
  });
  const teamId = created.team.id;
  const userIds = members.map((member) => member.userId);
  await owner.api.post(`/api/v1/teams/${teamId}/members`, { userIds });
  const made = await owner.api.post<{ conversation: { id: string } }>(
    `/api/v1/teams/${teamId}/channels`,
    { requestId: randomUUID(), title: channel, visibility: 'private' },
  );
  await owner.api.post(`/api/v1/channels/${made.conversation.id}/members`, { userIds });
  return made.conversation.id;
}
