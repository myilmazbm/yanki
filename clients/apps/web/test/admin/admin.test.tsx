// The admin panel's K11 (a) line and its message link: a private channel's members are never
// asked for (the person is found in the directory instead), its topic is not shown, and a text is
// a message link only when it names exactly a conversation and a message.
import { cleanup, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { ChatClientProvider, DirectoryProvider } from '@yanki/hooks';
import { createTranslator } from '@yanki/i18n';
import { afterEach, beforeEach, expect, test } from 'vitest';
import { AdminPanel } from '../../src/admin/AdminPanel.tsx';
import { parseMessageLink } from '../../src/admin/link.ts';
import { adminMessages } from '../../src/admin/messages.ts';
import { createAppServices, ServicesProvider } from '../../src/platform/services.tsx';
import { UiProvider } from '../../src/ui/index.ts';
import { fakeNode, respond } from '../harness.tsx';
import { FakeChat } from '../nav/fake-chat.ts';

const t = createTranslator(adminMessages, 'tr');
const TEAM = '0193a2b4-0000-7000-8000-0000000000d1';
const SECRET = '0193a2b4-0000-7000-8000-0000000000d2';
const OWNER = '0193a2b4-0000-7000-8000-0000000000d3';

beforeEach(() => {
  window.scrollTo = () => undefined;
});
afterEach(cleanup);

test('a message link names a conversation and a message, and nothing else is a link', () => {
  const conversation = '0193A2B4-0000-7000-8000-000000000001';
  const message = '0193a2b4-0000-7000-8000-000000000002';
  expect(
    parseMessageLink(`https://yanki.corp.example/chat/${conversation}?message=${message}`),
  ).toEqual({
    conversationId: conversation.toLowerCase(),
    messageId: message,
  });
  expect(parseMessageLink(`${conversation} ${conversation}`)).toBeUndefined();
  expect(parseMessageLink(`${conversation} ${message} ${OWNER}`)).toBeUndefined();
  expect(parseMessageLink('no ids here')).toBeUndefined();
});

test('a private channel shows no topic and never has its member list read', async () => {
  const user = userEvent.setup();
  const node = fakeNode({
    'GET /api/v1/admin/nodes': [() => respond(200, { nodes: [] })],
    'GET /api/v1/admin/teams?limit=100': [
      () =>
        respond(200, {
          teams: [
            { id: TEAM, name: 'Finans', ownerCount: 1, memberCount: 4, generalChannelId: TEAM },
          ],
        }),
    ],
    [`GET /api/v1/admin/teams/${TEAM}/channels?limit=100`]: [
      () =>
        respond(200, {
          channels: [
            {
              id: SECRET,
              teamId: TEAM,
              title: 'Bordro',
              visibility: 'private',
              ownerId: OWNER,
              memberCount: 3,
              isMember: false,
            },
          ],
        }),
    ],
    [`GET /api/v1/admin/teams/${TEAM}/members?limit=200`]: [
      () => respond(200, { members: [{ userId: OWNER, role: 'owner' }] }),
    ],
  });
  const chat = new FakeChat();
  render(
    <UiProvider>
      <ServicesProvider
        services={createAppServices({ origin: 'http://localhost', fetch: node.fetch })}
      >
        <ChatClientProvider client={chat.client}>
          <DirectoryProvider cache={chat.directory}>
            <AdminPanel />
          </DirectoryProvider>
        </ChatClientProvider>
      </ServicesProvider>
    </UiProvider>,
  );

  await user.click(screen.getByRole('button', { name: t('screen_moderation') }));
  await user.click(await screen.findByRole('button', { name: t('manage') }));
  const channels = await screen.findByRole('table', { name: t('channelsHeading') });
  const row = (await within(channels).findByText('Bordro')).closest('tr');
  if (row === null) throw new Error('no channel row');
  expect(within(row).getByText(t('privateTopicHidden'))).toBeTruthy();

  await user.click(within(row).getByRole('button', { name: t('channelMembers') }));
  expect(await screen.findByText(t('privateMembersClosed'))).toBeTruthy();
  expect(node.calls.filter((call) => call.includes('channelId='))).toEqual([]);
});
