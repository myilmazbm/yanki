// Flow B15 (flows.md, P20 (fz)): two teams' Generals are told apart outside the team tree: the
// Chat list and Ctrl+K name each "General · team", the header too; a channel with a name the team
// already shows is offered instead of being created a second time.
import { randomUUID } from 'node:crypto';
import { expect, test } from './fixtures.ts';
import { chatList, composer, textsOf } from './chat.ts';
import { PEOPLE_N } from './people.ts';
import { openTeam, teamTab } from './teams.ts';

test('two teams, two Generals: told apart in the list, in Ctrl+K and in the header', async ({
  person,
}) => {
  const ada = await person(PEOPLE_N.names);
  const t = textsOf(ada);
  for (const name of ['Kuzey Depo', 'Güney Depo'])
    await ada.api.post('/api/v1/teams', { requestId: randomUUID(), name });
  const general = t.data('generalChannel');

  // The Chat list: each General with its team after it, in one run of text.
  const list = chatList(ada.page, t);
  await expect(list.getByRole('link', { name: `${general} · Kuzey Depo` })).toBeVisible();
  await expect(list.getByRole('link', { name: `${general} · Güney Depo` })).toBeVisible();

  // Ctrl+K finds a General by its team's name, and only that one.
  await ada.page.keyboard.press('Control+K');
  const jump = ada.page.getByRole('dialog', { name: t.sidebar('jumpTitle') });
  await expect(jump.getByRole('combobox', { name: t.sidebar('jumpField') })).toBeFocused();
  await ada.page.keyboard.type('güney');
  const options = jump.getByRole('option');
  await expect(options).toHaveCount(1);
  await expect(options).toHaveText(`${general} · Güney Depo`);
  await ada.page.keyboard.press('Enter');
  await expect(jump).toBeHidden();
  await expect(composer(ada.page, t)).toBeEnabled();
  await expect(
    ada.page.getByRole('heading', { name: `${general} · Güney Depo`, level: 2, exact: true }),
  ).toBeVisible();

  // A second "general" in Kuzey Depo: the team shows one, so it is offered, not created.
  await openTeam(ada.page, t, 'Kuzey Depo');
  await teamTab(ada.page, t, 'tabChannels');
  await ada.page.getByRole('button', { name: t.teams('createChannel') }).click();
  const dialog = ada.page.getByRole('dialog', { name: t.teams('createChannelTitle') });
  await dialog.getByRole('textbox', { name: t.teams('channelName') }).fill('GENEL');
  await expect(dialog.getByText(t.teams('channelExists', { name: general }))).toBeVisible();
  await expect(dialog.getByRole('button', { name: t.teams('create') })).toBeDisabled();
  await dialog.getByRole('button', { name: t.teams('goToChannel') }).click();
  await expect(dialog).toBeHidden();
  await expect(ada.page).toHaveURL(/\/teams\/channel\/[0-9a-f-]{36}/);
  // Nothing was created: the team still has its one channel.
  const teams = await ada.api.get<{ teams: { id: string; name: string }[] }>('/api/v1/teams');
  const kuzey = teams.teams.find((team) => team.name === 'Kuzey Depo');
  const channels = await ada.api.get<{ channels: unknown[] }>(
    `/api/v1/teams/${kuzey?.id ?? ''}/channels`,
  );
  expect(channels.channels).toHaveLength(1);
});
