// Flows B1 and B2 (flows.md): a team with an open channel that a member finds and joins (one of
// them reads the screens in English), and a private channel with its management: invitation,
// name and topic, archive, the notify level.
import { expect, test } from './fixtures.ts';
import {
  composer,
  chatList,
  messageRows,
  send,
  serverHistory,
  textsOf,
  turkishOnScreen,
} from './chat.ts';
import { PEOPLE_B } from './people.ts';
import {
  addPeople,
  addToTeam,
  createChannel,
  createTeam,
  openTeam,
  openTeams,
  teamChannels,
  teamTab,
} from './teams.ts';
import { turkishOnlyPhrases } from './text.ts';

test('team and open channel: create, add, join, write both ways', async ({ person }) => {
  const [ownerOrdinal, memberOrdinal] = PEOPLE_B.openChannel;
  const ada = await person(ownerOrdinal);
  const can = await person(memberOrdinal, { locale: 'en' });
  const t = textsOf(ada);
  const en = textsOf(can);

  const team = 'Kuzey Ekibi';
  const teamId = await createTeam(ada.page, t, team, 'Uçtan uca deneme takımı');
  await addToTeam(ada.page, t, team, [can.displayName]);
  const channelId = await createChannel(ada.page, t, {
    name: 'duyurular',
    topic: 'Haftalık duyurular',
    visibility: 'public',
  });
  await send(ada.page, t, 'Duyurular kanalı açıldı.');

  // Can (English): the team is his, General is his already, the open channel is offered to join.
  await openTeams(can.page, en);
  const tree = can.page.getByRole('list', { name: en.teams('channelsOf', { name: team }) });
  await expect(tree.getByRole('link', { name: en.teams('general') })).toBeVisible();
  await openTeam(can.page, en, team);
  const row = teamChannels(can.page, en, team)
    .getByRole('listitem')
    .filter({ hasText: 'duyurular' });
  await expect(row).toContainText('Haftalık duyurular');
  await row.getByRole('button', { name: en.teams('join') }).click();
  await expect(can.page).toHaveURL(new RegExp(`/teams/channel/${channelId}`));
  await expect(messageRows(can.page, en, 'Duyurular kanalı açıldı.')).toBeVisible();

  // The channel's header opens its details on the team page; closing them, or Back, returns to
  // the conversation and the focus to the header's button (P20 (hc) 3).
  const channelDetails = can.page.getByRole('dialog', {
    name: `${en.teams('channelDetailsTitle', { name: 'duyurular' })} · ${team}`,
  });
  for (const close of ['Escape', 'back'] as const) {
    await can.page.getByRole('button', { name: en.timeline('channelDetails') }).click();
    await expect(channelDetails).toBeVisible();
    await expect(can.page).toHaveURL(new RegExp(`/teams/${teamId}\\?channel=${channelId}`));
    if (close === 'Escape') await can.page.keyboard.press('Escape');
    else await can.page.goBack();
    await expect(channelDetails).toBeHidden();
    await expect(can.page).toHaveURL(new RegExp(`/teams/channel/${channelId}$`));
    await expect(messageRows(can.page, en, 'Duyurular kanalı açıldı.')).toBeVisible();
    // The keyboard's place comes back with it: the header's button, not the page's body.
    await expect(
      can.page.getByRole('button', { name: en.timeline('channelDetails') }),
    ).toBeFocused();
  }
  await send(can.page, en, 'Joined, thanks.');
  await expect(messageRows(ada.page, t, 'Joined, thanks.')).toHaveCount(1);

  // No Turkish text of the app on Can's English screens (the channel, the team page).
  const phrases = turkishOnlyPhrases();
  expect(await turkishOnScreen(can.page, phrases)).toEqual([]);
  await openTeam(can.page, en, team);
  expect(await turkishOnScreen(can.page, phrases)).toEqual([]);

  // The server: both in the channel, the two messages once each.
  const members = await ada.api.get<{ members: { userId: string }[] }>(
    `/api/v1/conversations/${channelId}/members`,
  );
  expect(members.members.map((member) => member.userId).sort()).toEqual(
    [ada.userId, can.userId].sort(),
  );
  const history = await serverHistory(can.api, channelId);
  expect(history.map((message) => message.body)).toEqual([
    'Duyurular kanalı açıldı.',
    'Joined, thanks.',
  ]);
  const teams = await can.api.get<{ teams: { id: string }[] }>('/api/v1/teams');
  expect(teams.teams.map((entry) => entry.id)).toContain(teamId);

  // "Open the channel" and leaving the channel, in the details the header opened, leave no stale
  // entry in the history (P20 (hd)): Back goes where it went from the conversation (the team's
  // member list here), never to the details or to a conversation Can has left.
  const conversation = new RegExp(`/teams/channel/${channelId}$`);
  const before = new RegExp(`/teams/${teamId}\\?tab=members$`);
  await teamTab(can.page, en, 'tabMembers');
  await expect(can.page).toHaveURL(before);
  await can.page
    .getByRole('list', { name: en.teams('channelsOf', { name: team }) })
    .getByRole('link', { name: /^duyurular/ })
    .click();
  await expect(can.page).toHaveURL(conversation);
  await can.page.getByRole('button', { name: en.timeline('channelDetails') }).click();
  await channelDetails.getByRole('link', { name: en.teams('openChannel') }).click();
  await expect(channelDetails).toBeHidden();
  await expect(can.page).toHaveURL(conversation);
  await can.page.goBack();
  await expect(can.page).toHaveURL(before);
  await can.page.goForward();
  await expect(can.page).toHaveURL(conversation);
  await expect(channelDetails).toBeHidden();

  await can.page.getByRole('button', { name: en.timeline('channelDetails') }).click();
  await channelDetails.getByRole('button', { name: en.teams('leaveChannel') }).click();
  await can.page
    .getByRole('dialog', { name: en.teams('leaveChannelTitle', { name: 'duyurular' }) })
    .getByRole('button', { name: en.teams('leaveChannel') })
    .click();
  await expect(channelDetails).toBeHidden();
  await expect(can.page).toHaveURL(new RegExp(`/teams/${teamId}$`));
  await can.page.goBack();
  await expect(can.page).toHaveURL(before);
  await expect(channelDetails).toBeHidden();
});

test('private channel: invitation, name and topic, admin role, archive, notify level', async ({
  person,
}) => {
  const [ownerOrdinal, invitedOrdinal, otherOrdinal] = PEOPLE_B.privateChannel;
  const ada = await person(ownerOrdinal);
  const can = await person(invitedOrdinal);
  const dan = await person(otherOrdinal);
  const t = textsOf(ada);

  const team = 'Güney Ekibi';
  await createTeam(ada.page, t, team, 'Özel kanal denemesi');
  await addToTeam(ada.page, t, team, [can.displayName, dan.displayName]);
  const channelId = await createChannel(ada.page, t, {
    name: 'bütçe',
    topic: 'Yalnız davetliler',
    visibility: 'private',
  });
  await send(ada.page, t, 'Bütçe taslağı burada.');

  // Ada invites Can from the channel's details: the team page's button (the tree on the left
  // offers the same details once it lists the channel).
  await openTeam(ada.page, t, team);
  await ada.page
    .getByRole('main')
    .getByRole('button', { name: t.teams('channelSettings', { name: 'bütçe' }) })
    .click();
  const details = ada.page.getByRole('dialog', {
    name: t.teams('channelDetailsTitle', { name: 'bütçe' }),
  });
  await details.getByRole('button', { name: t.teams('addMembers') }).click();
  await addPeople(
    ada.page.getByRole('dialog', { name: t.teams('addChannelMembersTitle', { name: 'bütçe' }) }),
    t,
    [can.displayName],
  );

  // Can sees it and its history; Dan, in the same team, does not see it at all.
  await openTeams(can.page, t);
  await can.page
    .getByRole('list', { name: t.teams('channelsOf', { name: team }) })
    .getByRole('link', { name: 'bütçe' })
    .click();
  await expect(messageRows(can.page, t, 'Bütçe taslağı burada.')).toBeVisible();
  await openTeam(dan.page, t, team);
  await expect(teamChannels(dan.page, t, team).getByRole('listitem').first()).toBeVisible();
  await expect(teamChannels(dan.page, t, team).getByText('bütçe')).toHaveCount(0);
  expect(await dan.api.status('GET', `/api/v1/conversations/${channelId}/messages?limit=1`)).toBe(
    404,
  );

  // Can's notify level: only mentions, kept by the server.
  await can.page.getByRole('link', { name: t.shell('navChat'), exact: true }).click();
  // Outside the team's tree a channel carries its team's name (P20 (fz)).
  await can.page
    .getByRole('button', { name: t.sidebar('options', { name: `bütçe · ${team}` }) })
    .click();
  await can.page.getByRole('menuitemradio', { name: t.sidebar('notifyMentions') }).click();
  await expect
    .poll(async () => {
      const sync = await can.api.get<{ conversations: { id: string; notifyLevel?: string }[] }>(
        '/api/v1/sync',
      );
      return sync.conversations.find((row) => row.id === channelId)?.notifyLevel;
    })
    .toBe('mentions');

  // Ada renames it and changes the topic; Can's list follows.
  await details.getByRole('textbox', { name: t.teams('channelName') }).fill('bütçe 2027');
  await details.getByRole('textbox', { name: t.teams('channelTopic') }).fill('Kesinleşen bütçe');
  await details.getByRole('button', { name: t.teams('save') }).click();
  // The details now carry the new name.
  const renamed = ada.page.getByRole('dialog', {
    name: t.teams('channelDetailsTitle', { name: 'bütçe 2027' }),
  });
  await expect(renamed.getByText('Kesinleşen bütçe')).toBeVisible();
  await expect(chatList(can.page, t).getByRole('link', { name: 'bütçe 2027' })).toBeVisible();

  // Ada makes Can a channel admin, then takes the role back: an admin's action comes and goes in
  // the details Can has open, without a reload.
  await chatList(can.page, t).getByRole('link', { name: 'bütçe 2027' }).click();
  await can.page.getByRole('button', { name: t.timeline('channelDetails') }).click();
  const canDetails = can.page.getByRole('dialog', {
    name: `${t.teams('channelDetailsTitle', { name: 'bütçe 2027' })} · ${team}`,
  });
  const adminAction = canDetails.getByRole('button', { name: t.teams('addMembers') });
  await expect(canDetails.getByText(t.teams('roleMember')).first()).toBeVisible();
  await expect(adminAction).toHaveCount(0);
  for (const give of [true, false]) {
    await renamed
      .getByRole('button', { name: t.teams('memberActions', { name: can.displayName }) })
      .click();
    const action = t.teams(give ? 'makeAdmin' : 'removeAdmin');
    await ada.page.getByRole('menuitem', { name: action }).click();
    const role = ada.page.getByRole('dialog', {
      name: t.teams(give ? 'makeAdminTitle' : 'removeAdminTitle', { name: can.displayName }),
    });
    await role.getByRole('button', { name: t.teams('changeRole') }).click();
    await expect(role).toBeHidden();
    await expect(adminAction).toHaveCount(give ? 1 : 0);
  }
  await can.page.keyboard.press('Escape');
  await expect(canDetails).toBeHidden();

  // Archived after a confirmation: Can can read, not write.
  await renamed.getByRole('button', { name: t.teams('archive') }).click();
  const confirm = ada.page.getByRole('dialog', {
    name: t.teams('archiveTitle', { name: 'bütçe 2027' }),
  });
  await confirm.getByRole('button', { name: t.teams('archive') }).click();
  await expect(confirm).toBeHidden();
  await chatList(can.page, t).getByRole('link', { name: 'bütçe 2027' }).click();
  await expect(messageRows(can.page, t, 'Bütçe taslağı burada.')).toBeVisible();
  await expect(composer(can.page, t)).toBeDisabled();
  await expect(can.page.getByText(t.composer('archived')).first()).toBeVisible();
});
