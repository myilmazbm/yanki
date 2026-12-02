// Two channels of one name in one team are made hard (P20 (gy) 1; the server rule is M4's): the
// create dialog reads the team's list again on submit, a rename runs the same check, and a channel
// that turns out to have a namesake is told to its creator in place.
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { Channel, ChatClient, Page, Team } from '@yanki/core';
import { createTranslator } from '@yanki/i18n';
import { afterEach, beforeEach, expect, test } from 'vitest';
import { teamsMessages } from '../../src/features/teams/messages.ts';
import { validateTeamSearch } from '../../src/features/teams/routes.ts';
import { TeamPage } from '../../src/features/teams/TeamPage.tsx';
import { FakeChat, view } from '../nav/fake-chat.ts';
import { renderAt } from './render.tsx';

const t = createTranslator(teamsMessages, 'tr');
// Shaped as the server makes them (SequentialGuid: random first half, growing last group), so their
// order as strings says nothing about which came first. CREATED sorts before OTHER on purpose.
const TEAM = 'c41e7a02-93d5-4b8f-a1e6-3d2c00000001';
const GENERAL = '5a9f0c3e-17b2-4e64-9d80-3d2c00000002';
const MINE = '8e2d4b61-a05c-4f13-b7e9-3d2c00000003';
const OTHER = 'f07b3c19-6e8a-4d25-8c41-3d2c00000004';
const CREATED = '2b6c8d40-f1e3-4a97-95d2-3d2c00000009';

beforeEach(() => {
  window.scrollTo = () => undefined;
});
afterEach(cleanup);

function channel(id: string, title: string | undefined, patch: Partial<Channel> = {}): Channel {
  return {
    id,
    teamId: TEAM,
    ...(title === undefined ? {} : { title }),
    visibility: 'public',
    general: title === undefined,
    archived: false,
    memberCount: 1,
    isMember: false,
    ...patch,
  };
}

/** The team's list as the server answers it now; each read takes the next answer, the last stays. */
function teamClient(answers: Channel[][]) {
  const chat = new FakeChat();
  const team: Team = { id: TEAM, name: 'Operasyon', role: 'owner', generalChannelId: GENERAL };
  chat.publish({ teams: [{ team, channelIds: [GENERAL] }] });
  chat.put(view(GENERAL, { type: 'channel', teamId: TEAM, general: true, role: 'member' }));
  const calls: string[] = [];
  let reads = 0;
  Object.assign(chat.client, {
    refreshTeams: () => Promise.resolve(),
    members: () => Promise.resolve({ membersRev: 1n, members: [] }),
    teamsApi: {
      channels: (): Promise<Page<Channel>> => {
        const items = answers[Math.min(reads, answers.length - 1)] ?? [];
        reads += 1;
        return Promise.resolve({ items });
      },
      updateChannel: (id: string, patch: { title?: string }) => {
        calls.push(`rename ${id} ${patch.title ?? ''}`);
        return Promise.resolve(channel(id, patch.title, { isMember: true }));
      },
    },
    createChannel: (_team: string, request: { title: string }) => {
      calls.push(`create ${request.title}`);
      return Promise.resolve({ conversation: { id: CREATED } });
    },
    // Only the members the screen calls; the cast keeps the fake small.
  } as unknown as Partial<ChatClient>);
  return { chat, calls };
}

const general = channel(GENERAL, undefined, { isMember: true });

test('a channel made by someone else after the dialog opened is found on submit; nothing is created', async () => {
  const user = userEvent.setup();
  // The page reads the list without it; the submit's read sees Ayşe's channel of a minute ago.
  const { chat, calls } = teamClient([[general], [general, channel(OTHER, 'Duyurular')]]);
  renderAt(chat, 'teams/$teamId', `/teams/${TEAM}`, TeamPage, validateTeamSearch);
  await user.click(await screen.findByRole('button', { name: t('createChannel') }));
  const dialog = await screen.findByRole('dialog', { name: t('createChannelTitle') });
  await user.type(within(dialog).getByRole('textbox', { name: t('channelName') }), 'duyurular');
  await user.click(within(dialog).getByRole('button', { name: t('create') }));

  await within(dialog).findByText(t('channelExists', { name: 'Duyurular' }));
  expect(within(dialog).getByRole('button', { name: t('join') })).toBeTruthy();
  expect(within(dialog).getByRole('button', { name: t('create') })).toHaveProperty(
    'disabled',
    true,
  );
  expect(calls).toEqual([]);
});

test('a channel created beside a namesake is told to its creator, with the way to the other one', async () => {
  const user = userEvent.setup();
  // Both submit reads saw no namesake; the read after the create shows the other one (its id sorts
  // after the created one's: no order of ids decides who is told).
  const { chat, calls } = teamClient([
    [general],
    [general],
    [general, channel(OTHER, 'DUYURULAR'), channel(CREATED, 'duyurular', { isMember: true })],
  ]);
  renderAt(chat, 'teams/$teamId', `/teams/${TEAM}`, TeamPage, validateTeamSearch);
  await user.click(await screen.findByRole('button', { name: t('createChannel') }));
  const dialog = await screen.findByRole('dialog', { name: t('createChannelTitle') });
  await user.type(within(dialog).getByRole('textbox', { name: t('channelName') }), 'duyurular');
  await user.click(within(dialog).getByRole('button', { name: t('create') }));

  await within(dialog).findByText(t('channelCreatedNamesake', { name: 'duyurular' }));
  expect(calls).toEqual(['create duyurular']);
  expect(within(dialog).getByRole('button', { name: t('join') })).toBeTruthy();
  expect(within(dialog).getByRole('button', { name: t('openNewChannel') })).toBeTruthy();
});

test("a rename runs the same check: the channel's own name in another case passes, another channel's is refused", async () => {
  const user = userEvent.setup();
  const mine = channel(MINE, 'İşler', { isMember: true });
  const sevkiyat = channel(OTHER, 'SEVKİYAT');
  // The page knows both; the save's read finds a channel made since under the second name tried.
  const { chat, calls } = teamClient([
    [general, mine, sevkiyat],
    [general, mine, sevkiyat],
    [general, mine, sevkiyat, channel(CREATED, 'Planlama')],
  ]);
  chat.put(view(MINE, { type: 'channel', teamId: TEAM, title: 'İşler', role: 'owner' }));
  renderAt(chat, 'teams/$teamId', `/teams/${TEAM}?channel=${MINE}`, TeamPage, validateTeamSearch);
  const dialog = await screen.findByRole('dialog', {
    name: `${t('channelDetailsTitle', { name: 'İşler' })} · Operasyon`,
  });
  const name = within(dialog).getByRole('textbox', { name: t('channelName') });
  const save = within(dialog).getByRole('button', { name: t('save') });

  // Another channel's name, folded: refused while typing.
  await user.clear(name);
  await user.type(name, 'sevkiyat');
  await within(dialog).findByText(t('channelExists', { name: 'SEVKİYAT' }));
  expect(save).toHaveProperty('disabled', true);

  // Its own name in other letters ("IŞLER" folds as "İşler"): a rename like any other.
  await user.clear(name);
  await user.type(name, 'IŞLER');
  expect(within(dialog).queryByText(t('channelExists', { name: 'SEVKİYAT' }))).toBeNull();
  await user.click(save);
  await waitFor(() => {
    expect(calls).toEqual([`rename ${MINE} IŞLER`]);
  });

  // A name made by someone else since the page read its list: the save's read refuses it.
  await user.clear(name);
  await user.type(name, 'planlama');
  await user.click(save);
  await within(dialog).findByText(t('channelExists', { name: 'Planlama' }));
  expect(calls).toEqual([`rename ${MINE} IŞLER`]);
});
