// The channel controls against the rule table (protocol "Takımlar ve kanallar", P4, P13 a, P15 a):
// a team owner sees a private channel he is not in without its members or content; a channel
// admin manages members but not roles and never the owner; a refusal is told in words.
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { YankiApiError } from '@yanki/core';
import type { Channel, ChatClient, ConversationMember, Page, Team } from '@yanki/core';
import { createTranslator } from '@yanki/i18n';
import { afterEach, beforeEach, expect, test } from 'vitest';
import { teamsMessages } from '../../src/features/teams/messages.ts';
import { validateTeamSearch } from '../../src/features/teams/routes.ts';
import { TeamPage } from '../../src/features/teams/TeamPage.tsx';
import { FakeChat, OTHER, SELF, view } from '../nav/fake-chat.ts';
import { renderAt } from './render.tsx';

const t = createTranslator(teamsMessages, 'tr');
const TEAM = '0193a2b4-0000-7000-8000-0000000000f1';
const GENERAL = '0193a2b4-0000-7000-8000-0000000000f2';
const SECRET = '0193a2b4-0000-7000-8000-0000000000f3';
const OPEN = '0193a2b4-0000-7000-8000-0000000000f4';
const OWNER = '0193a2b4-0000-7000-8000-00000000000c';

beforeEach(() => {
  window.scrollTo = () => undefined;
});
afterEach(cleanup);

function channel(id: string, patch: Partial<Channel>): Channel {
  return {
    id,
    teamId: TEAM,
    ...(patch.general === true ? {} : { title: `Channel ${id.slice(-2)}` }),
    visibility: 'public',
    general: false,
    archived: false,
    memberCount: 3,
    isMember: false,
    ...patch,
  };
}

/** A client whose team calls answer from the given channels and members, recording the calls. */
function teamClient(role: Team['role'], channels: Channel[], members: ConversationMember[]) {
  const chat = new FakeChat();
  const team: Team = { id: TEAM, name: 'Operasyon', role, generalChannelId: GENERAL };
  chat.publish({ teams: [{ team, channelIds: [GENERAL] }] });
  const calls: string[] = [];
  let removal: () => Promise<{ membersRev: bigint }> = () => Promise.resolve({ membersRev: 2n });
  Object.assign(chat.client, {
    refreshTeams: () => Promise.resolve(),
    members: (id: string) => {
      calls.push(`members ${id}`);
      return Promise.resolve({ membersRev: 1n, members });
    },
    teamsApi: {
      channels: (): Promise<Page<Channel>> => Promise.resolve({ items: channels }),
      removeChannelMember: (id: string, userId: string) => {
        calls.push(`remove ${id} ${userId}`);
        return removal();
      },
    },
    // Only the members the screen calls; the cast keeps the fake small.
  } as unknown as Partial<ChatClient>);
  return {
    chat,
    calls,
    refuseRemoval: () => {
      removal = () =>
        Promise.reject(new YankiApiError({ reason: 'http', message: 'forbidden', status: 403 }));
    },
  };
}

test('a team owner sees a private channel he is not in, without its members or content', async () => {
  const { chat, calls } = teamClient(
    'owner',
    [
      channel(GENERAL, { general: true, isMember: true }),
      channel(SECRET, { visibility: 'private', ownerId: OWNER, topic: 'Bütçe' }),
    ],
    [],
  );
  chat.put(view(GENERAL, { type: 'channel', teamId: TEAM, general: true, role: 'member' }));
  renderAt(chat, 'teams/$teamId', `/teams/${TEAM}?channel=${SECRET}`, TeamPage, validateTeamSearch);

  const dialog = await screen.findByRole('dialog', {
    // The open dialog hides the team's page: its title names the team (P20 (fz)).
    name: `${t('channelDetailsTitle', { name: `Channel ${SECRET.slice(-2)}` })} · Operasyon`,
  });
  // P4: name, topic and archive are his to change; the channel is shown, its inside is not.
  expect(within(dialog).getByRole('textbox', { name: t('channelName') })).toBeTruthy();
  expect(within(dialog).getByRole('button', { name: t('archive') })).toBeTruthy();
  expect(within(dialog).getByText(t('ownerPrivateNote'))).toBeTruthy();
  expect(within(dialog).queryByRole('button', { name: t('join') })).toBeNull();
  expect(within(dialog).queryByRole('link', { name: t('openChannel') })).toBeNull();
  expect(within(dialog).queryByRole('heading', { name: t('members') })).toBeNull();
  expect(within(dialog).queryByRole('button', { name: t('addMembers') })).toBeNull();
  expect(calls).toEqual([]);
});

test('a channel admin removes members but never the owner, gives no roles, and hears a refusal in words', async () => {
  const user = userEvent.setup();
  const { chat, calls, refuseRemoval } = teamClient(
    'member',
    [channel(OPEN, { isMember: true, ownerId: OWNER })],
    [
      { userId: SELF, role: 'admin' },
      { userId: OTHER, role: 'member' },
      { userId: OWNER, role: 'owner' },
    ],
  );
  chat.put(view(OPEN, { type: 'channel', teamId: TEAM, role: 'admin', title: 'Channel f4' }));
  chat.directory.remember([
    { id: OTHER, displayName: 'Ayşe Yılmaz', active: true },
    { id: OWNER, displayName: 'Can Demir', active: true },
  ]);
  renderAt(chat, 'teams/$teamId', `/teams/${TEAM}?channel=${OPEN}`, TeamPage, validateTeamSearch);

  const dialog = await screen.findByRole('dialog', {
    name: `${t('channelDetailsTitle', { name: 'Channel f4' })} · Operasyon`,
  });
  await within(dialog).findByRole('list', { name: t('membersOf', { name: 'Channel f4' }) });
  expect(within(dialog).getByRole('button', { name: t('addMembers') })).toBeTruthy();
  // The owner's row has no actions; the admin role is the channel owner's to give.
  expect(
    within(dialog).queryByRole('button', { name: t('memberActions', { name: 'Can Demir' }) }),
  ).toBeNull();
  await user.click(
    within(dialog).getByRole('button', { name: t('memberActions', { name: 'Ayşe Yılmaz' }) }),
  );
  expect(screen.queryByRole('menuitem', { name: t('makeAdmin') })).toBeNull();
  await user.click(screen.getByRole('menuitem', { name: t('removeFromChannel') }));

  // Meanwhile the server took the admin role away: its 403 is told in the screen's words.
  refuseRemoval();
  const confirm = await screen.findByRole('dialog', {
    name: t('removeFromChannelTitle', { name: 'Ayşe Yılmaz' }),
  });
  await user.click(within(confirm).getByRole('button', { name: t('remove') }));
  await within(confirm).findByText(t('forbiddenChannelMember'));
  expect(calls).toContain(`remove ${OPEN} ${OTHER}`);
});
