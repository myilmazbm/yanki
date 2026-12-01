// The admin panel's K11 (a) line and its message link: a private channel's members are never
// asked for (the person is found in the directory instead), its topic is not shown, and a text is
// a message link only when it names exactly a conversation and a message. The loss audit's result
// column fails a day the server's own flag would call complete.
import { cleanup, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { ChatClientProvider, DirectoryProvider } from '@yanki/hooks';
import { createTranslator } from '@yanki/i18n';
import { afterEach, beforeEach, expect, test } from 'vitest';
import { AdminPanel } from '../../src/admin/AdminPanel.tsx';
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

test('the loss audit result calls a row with a failed send or without an audit a failed day', async () => {
  const user = userEvent.setup();
  const [CLEAN, FAILED, SILENT] = ['e1', 'e2', 'e3'].map(
    (end) => `0193a2b4-0000-7000-8000-0000000000${end}`,
  ) as [string, string, string];
  const day = new Date().toISOString().slice(0, 10);
  const row = (sessionId: string, audits: number, failedOperations: number) => ({
    sessionId,
    userId: OWNER,
    platform: 'web',
    firstSeenAt: `${day}T08:00:00Z`,
    lastSeenAtLeast: `${day}T08:00:00Z`,
    requests: audits,
    auditsCompleted: audits,
    conversationsChecked: audits,
    mismatches: 0,
    failedOperations,
    // The server's flag counts audits and mismatches only (exit criterion 8 counts more).
    complete: audits > 0,
    ...(audits > 0 ? { lastCompletedAt: `${day}T08:00:10Z` } : {}),
  });
  const node = fakeNode({
    'GET /api/v1/admin/nodes': [() => respond(200, { nodes: [] })],
    [`GET /api/v1/admin/loss-audit?day=${day}&limit=200`]: [
      () =>
        respond(200, {
          day,
          enabled: true,
          rows: [row(CLEAN, 1, 0), row(FAILED, 1, 2), row(SILENT, 0, 0)],
        }),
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

  await user.click(screen.getByRole('button', { name: t('screen_lossAudit') }));
  const table = await screen.findByRole('table', { name: t('lossTitle') });
  const result = async (sessionId: string) => {
    const cell = (await within(table).findByText(sessionId)).closest('tr');
    if (cell === null) throw new Error('no row');
    return within(cell).getAllByRole('cell')[0]?.textContent;
  };
  expect(await result(CLEAN)).toBe(t('lossComplete'));
  expect(await result(FAILED)).toBe(t('lossFailedOperations'));
  expect(await result(SILENT)).toBe(t('lossIncomplete'));
  expect(
    screen.getByText(new RegExp(t('lossLoaded', { count: '3', incomplete: '2' }))),
  ).toBeTruthy();
});
