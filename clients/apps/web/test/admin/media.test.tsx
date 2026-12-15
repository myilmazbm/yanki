// The admin panel's M5 screens say what the data says and no more: a media node's health is the
// answering server's last probe (an unhealthy node is never shown healthy, and says why from the
// reason the answer carries, P47 b); a live call on a node this server does not know is marked; a
// removed person's row names who removed them; push off shows a sentence, never numbers. The jobs
// list marks the standing rows of the call jobs and the push rule and reads their count as passes.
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
const CALL = '0193a2b4-0000-7000-8000-0000000000e1';
const ORPHAN = '0193a2b4-0000-7000-8000-0000000000e2';
const ANA = '0193a2b4-0000-7000-8000-0000000000e3';
const CAN = '0193a2b4-0000-7000-8000-0000000000e4';
const ANA_NAME = 'Ana Demir';

beforeEach(() => {
  window.scrollTo = () => undefined;
});
afterEach(cleanup);

function renderPanel(routes: Parameters<typeof fakeNode>[0]) {
  const node = fakeNode({
    'GET /api/v1/admin/nodes': [() => respond(200, { nodes: [] })],
    ...routes,
  });
  const chat = new FakeChat();
  chat.directory.remember([{ id: ANA, displayName: ANA_NAME, active: true }]);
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
  return node;
}

const NODES = {
  nodes: [
    {
      name: 'media-1',
      healthy: true,
      rooms: 2,
      participants: 5,
      checkedAt: '2026-12-15T08:00:00Z',
    },
    {
      name: 'media-2',
      healthy: false,
      rooms: 0,
      participants: 0,
      checkedAt: '2026-12-15T08:00:01Z',
      failure: 'key_missing',
    },
    { name: 'media-3', healthy: false, rooms: 0, participants: 0 },
  ],
};

test('media nodes, live calls and push: each says what the answer says', async () => {
  const user = userEvent.setup();
  renderPanel({
    'GET /api/v1/admin/media/nodes': [() => respond(200, NODES), () => respond(200, NODES)],
    'GET /api/v1/admin/media/calls?limit=50': [
      () =>
        respond(200, {
          calls: [
            {
              id: ORPHAN,
              kind: 'CALL_KIND_MEETING',
              state: 'CALL_STATE_ACTIVE',
              startedAt: '2026-12-15T07:59:00Z',
              participants: [
                { userId: ANA, state: 'CALL_PARTICIPANT_STATE_JOINED', role: 'host' },
                {
                  userId: CAN,
                  state: 'CALL_PARTICIPANT_STATE_REMOVED',
                  role: 'participant',
                  removedBy: ANA,
                },
              ],
              node: 'media-gone',
            },
            {
              id: CALL,
              kind: 'CALL_KIND_DIRECT',
              state: 'CALL_STATE_RINGING',
              startedAt: '2026-12-15T07:58:00Z',
              participants: [
                { userId: ANA, state: 'CALL_PARTICIPANT_STATE_JOINED', role: 'participant' },
                { userId: CAN, state: 'CALL_PARTICIPANT_STATE_RINGING', role: 'participant' },
              ],
              conversationId: CALL,
              node: 'media-1',
            },
          ],
        }),
    ],
    'GET /api/v1/admin/push': [
      () => respond(200, { enabled: false, direct: false, devices: 7, subscriptions: 3 }),
    ],
  });

  // Nodes: whose view it is; the unhealthy and the never-probed node are not healthy, and the
  // probed one says why.
  await user.click(screen.getByRole('button', { name: t('screen_mediaNodes') }));
  expect(screen.getByText(t('mediaNodesHint'))).toBeTruthy();
  const nodes = await screen.findByRole('table', { name: t('mediaNodesTitle') });
  const row = (name: string) => {
    const found = within(nodes).getByText(name).closest('tr');
    if (found === null) throw new Error(`no row ${name}`);
    return within(found);
  };
  expect(row('media-1').getByText(t('mediaHealthy'))).toBeTruthy();
  expect(row('media-2').getByText(t('mediaFailure_key_missing'))).toBeTruthy();
  expect(row('media-3').getByText(t('mediaNotProbed'))).toBeTruthy();
  expect(screen.getByText(t('mediaUnhealthyNote'))).toBeTruthy();

  // Calls: newest first as answered; the call on a node this server does not know is marked, the
  // other is not; people with their state and role.
  await user.click(screen.getByRole('button', { name: t('screen_liveCalls') }));
  const calls = await screen.findByRole('table', { name: t('liveCallsTitle') });
  const [orphan, direct] = within(calls).getAllByRole('row').slice(1);
  if (orphan === undefined || direct === undefined) throw new Error('two rows expected');
  expect(within(orphan).getByText(t('nodeNotConfigured'))).toBeTruthy();
  expect(within(orphan).getByText(t('linkMeeting'))).toBeTruthy();
  expect(within(orphan).getByText(`${t('seat_joined')} · ${t('callRole_host')}`)).toBeTruthy();
  // The remover by name, resolved through the directory like the people's own names.
  expect(within(orphan).getByText(t('seatRemovedBy', { name: ANA_NAME }))).toBeTruthy();
  const removedBy = t('seatRemovedBy', { name: '' });
  expect(within(direct).queryAllByText((text) => text.startsWith(removedBy))).toHaveLength(0);
  expect(within(direct).queryByText(t('nodeNotConfigured'))).toBeNull();
  expect(within(direct).getByText(t('callState_ringing'))).toBeTruthy();
  expect(within(direct).getByText(t('seat_ringing'))).toBeTruthy();

  // Push off: one sentence, no numbers pretending to be data.
  await user.click(screen.getByRole('button', { name: t('screen_push') }));
  expect(await screen.findByText(t('pushOff'))).toBeTruthy();
  expect(screen.queryByText(t('pushDevices'))).toBeNull();
  expect(screen.queryByText('7')).toBeNull();
});

test('no media node, no live call; push on through the relay with its numbers', async () => {
  const user = userEvent.setup();
  renderPanel({
    'GET /api/v1/admin/media/nodes': [
      () => respond(200, { nodes: [] }),
      () => respond(200, { nodes: [] }),
    ],
    'GET /api/v1/admin/media/calls?limit=50': [() => respond(200, { calls: [] })],
    'GET /api/v1/admin/push': [
      () => respond(200, { enabled: true, direct: false, devices: 1234, subscriptions: 56 }),
    ],
  });

  await user.click(screen.getByRole('button', { name: t('screen_mediaNodes') }));
  expect(await screen.findByText(t('mediaNoNodes'))).toBeTruthy();
  await user.click(screen.getByRole('button', { name: t('screen_liveCalls') }));
  expect(await screen.findByText(t('liveCallsNone'))).toBeTruthy();
  await user.click(screen.getByRole('button', { name: t('screen_push') }));
  expect(await screen.findByText(t('pushOnRelay'))).toBeTruthy();
  expect(screen.getByText('1.234')).toBeTruthy();
  expect(screen.getByText('56')).toBeTruthy();
  expect(screen.getByText(t('pushDoctor'))).toBeTruthy();
});

test('live calls: a failed read of the nodes is said, not shown as "no call is on an unknown node"', async () => {
  const user = userEvent.setup();
  renderPanel({
    'GET /api/v1/admin/media/nodes': [
      () => respond(500, { title: 'Internal Server Error', status: 500 }),
    ],
    'GET /api/v1/admin/media/calls?limit=50': [
      () =>
        respond(200, {
          calls: [
            {
              id: ORPHAN,
              kind: 'CALL_KIND_GROUP',
              state: 'CALL_STATE_ACTIVE',
              startedAt: '2026-12-15T07:59:00Z',
              participants: [
                { userId: ANA, state: 'CALL_PARTICIPANT_STATE_JOINED', role: 'participant' },
              ],
              node: 'media-gone',
            },
          ],
        }),
    ],
  });

  await user.click(screen.getByRole('button', { name: t('screen_liveCalls') }));
  const calls = await screen.findByRole('table', { name: t('liveCallsTitle') });
  expect(await screen.findByText(t('liveCallsNodesUnread'))).toBeTruthy();
  expect(within(calls).queryByText(t('nodeNotConfigured'))).toBeNull();
});

test('the jobs list marks the standing rows and reads their count as passes', async () => {
  const user = userEvent.setup();
  const job = (id: string, type: string, state: string, attempts: number, maxAttempts: number) => ({
    id,
    type,
    state,
    attempts,
    maxAttempts,
    runAt: '2026-12-15T08:00:30Z',
    createdAt: '2026-12-01T08:00:00Z',
  });
  renderPanel({
    'GET /api/v1/admin/jobs?limit=100': [
      () =>
        respond(200, {
          jobs: [
            job('0193a2b4-0000-7000-8000-0000000000f1', 'call-reconcile', 'pending', 1234, 1334),
            job('0193a2b4-0000-7000-8000-0000000000f2', 'call-ring', 'dead', 100, 100),
            job('0193a2b4-0000-7000-8000-0000000000f3', 'directory-sync', 'pending', 2, 5),
          ],
        }),
    ],
  });

  await user.click(screen.getByRole('button', { name: t('screen_jobs') }));
  const jobs = await screen.findByRole('table', { name: t('jobsTitle') });
  const [chain, dead, sync] = within(jobs).getAllByRole('row').slice(1);
  if (chain === undefined || dead === undefined || sync === undefined) throw new Error('rows');
  expect(within(chain).getByText(t('jobStanding'))).toBeTruthy();
  expect(within(chain).getByText(t('jobPasses', { value: '1.234' }))).toBeTruthy();
  // A dead chain row is a failure like any other: not marked, its count read as attempts.
  expect(within(dead).queryByText(t('jobStanding'))).toBeNull();
  expect(within(dead).getByText(t('attemptsOf', { value: '100', max: '100' }))).toBeTruthy();
  expect(within(sync).queryByText(t('jobStanding'))).toBeNull();
  expect(screen.getByText(t('jobStandingHint'))).toBeTruthy();
});
