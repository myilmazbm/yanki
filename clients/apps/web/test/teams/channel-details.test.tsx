// The open channel's header opens the channel's details on its team's page (K14, P20 (hc) 3), and
// closing them comes back to the conversation: by the dialog's close and by the browser's Back. A
// dialog opened on the team page itself closes onto the team page; so does one whose channel the
// user left meanwhile. A direct chat and a channel of a team the client does not know have no button.
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  Outlet,
  RouterProvider,
} from '@tanstack/react-router';
import type { AnyRoute } from '@tanstack/react-router';
import { act, cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { ChatClientProvider, DirectoryProvider } from '@yanki/hooks';
import type { Channel, ChatClient, Page, Team } from '@yanki/core';
import { createTranslator } from '@yanki/i18n';
import { afterEach, beforeEach, expect, test } from 'vitest';
import { teamsMessages } from '../../src/features/teams/messages.ts';
import { validateTeamSearch } from '../../src/features/teams/routes.ts';
import { TeamPage } from '../../src/features/teams/TeamPage.tsx';
import { ConversationHeader } from '../../src/features/timeline/index.ts';
import { timelineMessages } from '../../src/features/timeline/messages.ts';
import { UiProvider } from '../../src/ui/index.ts';
import { FakeChat, OTHER, view } from '../nav/fake-chat.ts';

const t = createTranslator(teamsMessages, 'tr');
const tl = createTranslator(timelineMessages, 'tr');
const TEAM = '0193a2b4-0000-7000-8000-0000000000f1';
const GENERAL = '0193a2b4-0000-7000-8000-0000000000f2';
const OPEN = '0193a2b4-0000-7000-8000-0000000000f4';
const DM = '0193a2b4-0000-7000-8000-0000000000f5';
const STRANGER = '0193a2b4-0000-7000-8000-0000000000f6';

beforeEach(() => {
  window.scrollTo = () => undefined;
});
afterEach(cleanup);

function channel(id: string, patch: Partial<Channel>): Channel {
  return {
    id,
    teamId: TEAM,
    title: 'depo',
    visibility: 'public',
    general: false,
    archived: false,
    memberCount: 3,
    isMember: true,
    ...patch,
  };
}

/**
 * The header on both routes of an open conversation, and the team page, in one router. `before`:
 * history entries ahead of `url` (the page the user came from).
 */
function renderApp(url: string, before: readonly string[] = []) {
  const chat = new FakeChat();
  const team: Team = { id: TEAM, name: 'Operasyon', role: 'member', generalChannelId: GENERAL };
  chat.publish({ teams: [{ team, channelIds: [GENERAL, OPEN] }] });
  chat.put(view(OPEN, { type: 'channel', teamId: TEAM, title: 'depo', role: 'member' }));
  chat.put(view(DM, { type: 'dm', dmPeerId: OTHER }));
  chat.put(view(STRANGER, { type: 'channel', teamId: 'unknown-team', title: 'uzak' }));
  Object.assign(chat.client, {
    refreshTeams: () => Promise.resolve(),
    members: () => Promise.resolve({ membersRev: 1n, members: [] }),
    teamsApi: {
      channels: (): Promise<Page<Channel>> =>
        Promise.resolve({ items: [channel(GENERAL, { general: true }), channel(OPEN, {})] }),
      leaveChannel: () => Promise.resolve(),
    },
  } as unknown as Partial<ChatClient>);
  const Header = ({ id }: { id: string }) => (
    <main aria-label="conversation">
      <ConversationHeader conversationId={id} />
    </main>
  );
  const root = createRootRoute();
  const app = createRoute({ getParentRoute: () => root, id: '_app', component: Outlet });
  const chatRoute = createRoute({
    getParentRoute: () => app,
    path: 'chat/$conversationId',
    component: function ChatScreen() {
      return <Header id={chatRoute.useParams().conversationId} />;
    },
  });
  const teamChannel = createRoute({
    getParentRoute: () => app,
    path: 'teams/channel/$conversationId',
    component: function TeamChannelScreen() {
      return <Header id={teamChannel.useParams().conversationId} />;
    },
  });
  const teamRoute = createRoute({
    getParentRoute: () => app,
    path: 'teams/$teamId',
    component: TeamPage,
    validateSearch: validateTeamSearch,
  });
  const router = createRouter({
    routeTree: root.addChildren([app.addChildren([chatRoute, teamChannel, teamRoute]) as AnyRoute]),
    history: createMemoryHistory({
      initialEntries: [...before, url],
      initialIndex: before.length,
    }),
  });
  render(
    <UiProvider>
      <ChatClientProvider client={chat.client}>
        <DirectoryProvider cache={chat.directory}>
          <RouterProvider router={router as never} />
        </DirectoryProvider>
      </ChatClientProvider>
    </UiProvider>,
  );
  return { chat, router };
}

const dialogName = `${t('channelDetailsTitle', { name: 'depo' })} · Operasyon`;

async function openFromHeader(user: ReturnType<typeof userEvent.setup>): Promise<HTMLElement> {
  const conversation = await screen.findByRole('main', { name: 'conversation' });
  await user.click(within(conversation).getByRole('button', { name: tl('channelDetails') }));
  return screen.findByRole('dialog', { name: dialogName });
}

test('the header opens the channel details; closing comes back to the conversation, on either route and by Back', async () => {
  const user = userEvent.setup();
  const { router } = renderApp(`/chat/${OPEN}`);
  await openFromHeader(user);
  expect(router.state.location.pathname).toBe(`/teams/${TEAM}`);
  expect(router.state.location.search).toEqual({ channel: OPEN, back: 'chat' });

  await user.keyboard('{Escape}');
  await waitFor(() => {
    expect(router.state.location.pathname).toBe(`/chat/${OPEN}`);
  });
  // A step back, not a new entry: the history holds the conversation once. The focus is back on
  // the header's button, not on the page's body.
  expect(router.history.canGoBack()).toBe(false);
  await waitFor(() => {
    expect(document.activeElement).toBe(screen.getByRole('button', { name: tl('channelDetails') }));
  });

  // The browser's Back while the dialog is open ends at the same place.
  await openFromHeader(user);
  act(() => {
    router.history.back();
  });
  await waitFor(() => {
    expect(router.state.location.pathname).toBe(`/chat/${OPEN}`);
  });
  expect(screen.queryByRole('dialog')).toBeNull();
  await waitFor(() => {
    expect(document.activeElement).toBe(screen.getByRole('button', { name: tl('channelDetails') }));
  });

  // From the Teams section's route of the conversation: back to that route.
  await act(() => router.navigate({ to: `/teams/channel/${OPEN}` as never }));
  await openFromHeader(user);
  await user.keyboard('{Escape}');
  await waitFor(() => {
    expect(router.state.location.pathname).toBe(`/teams/channel/${OPEN}`);
  });
});

test('after a reload of the details, closing replaces the entry with the conversation', async () => {
  const user = userEvent.setup();
  const { router } = renderApp(`/teams/${TEAM}?channel=${OPEN}&back=chat`);
  await screen.findByRole('dialog', { name: dialogName });
  await user.keyboard('{Escape}');
  await waitFor(() => {
    expect(router.state.location.pathname).toBe(`/chat/${OPEN}`);
  });
  await waitFor(() => {
    expect(document.activeElement).toBe(screen.getByRole('button', { name: tl('channelDetails') }));
  });
});

test('a dialog opened on the team page closes onto it; so does one whose channel the user left meanwhile', async () => {
  const user = userEvent.setup();
  const { chat, router } = renderApp(`/teams/${TEAM}`);
  const list = await screen.findByRole('list', { name: t('channelsOf', { name: 'Operasyon' }) });
  await user.click(
    await within(list).findByRole('button', { name: t('channelSettings', { name: 'depo' }) }),
  );
  await screen.findByRole('dialog', { name: dialogName });
  await user.keyboard('{Escape}');
  await waitFor(() => {
    expect(screen.queryByRole('dialog')).toBeNull();
  });
  expect(router.state.location.pathname).toBe(`/teams/${TEAM}`);
  expect(router.state.location.search).toEqual({});

  await act(() => router.navigate({ to: `/chat/${OPEN}` as never }));
  await openFromHeader(user);
  act(() => {
    chat.drop(OPEN);
  });
  await user.keyboard('{Escape}');
  await waitFor(() => {
    expect(screen.queryByRole('dialog')).toBeNull();
  });
  expect(router.state.location.pathname).toBe(`/teams/${TEAM}`);
  expect(router.state.location.search).toEqual({});
});

// P20 (hd): leaving the channel, or "open the channel", from details the header opened leaves no
// stale entry: Back goes where it went from the conversation.
test('after leaving the channel in the details the header opened, Back skips the conversation', async () => {
  const user = userEvent.setup();
  const { router } = renderApp(`/chat/${OPEN}`, [`/chat/${DM}`]);
  const dialog = await openFromHeader(user);
  await user.click(within(dialog).getByRole('button', { name: t('leaveChannel') }));
  await user.click(
    within(
      await screen.findByRole('dialog', { name: t('leaveChannelTitle', { name: 'depo' }) }),
    ).getByRole('button', { name: t('leaveChannel') }),
  );
  await waitFor(() => {
    expect(router.state.location.href).toBe(`/teams/${TEAM}`);
  });
  act(() => {
    router.history.back();
  });
  await waitFor(() => {
    expect(router.state.location.pathname).toBe(`/chat/${DM}`);
  });
  expect(router.history.canGoBack()).toBe(false);
});

test('"open the channel" from the details the header opened holds the conversation once', async () => {
  const user = userEvent.setup();
  const { router } = renderApp(`/chat/${OPEN}`, [`/chat/${DM}`]);
  const dialog = await openFromHeader(user);
  await user.click(within(dialog).getByRole('link', { name: t('openChannel') }));
  await waitFor(() => {
    expect(router.state.location.pathname).toBe(`/chat/${OPEN}`);
  });
  expect(screen.queryByRole('dialog')).toBeNull();
  act(() => {
    router.history.back();
  });
  await waitFor(() => {
    expect(router.state.location.pathname).toBe(`/chat/${DM}`);
  });

  // Opened directly on the details address: the channel replaces the details' entry.
  cleanup();
  const direct = renderApp(`/teams/${TEAM}?channel=${OPEN}&back=chat`, [`/chat/${DM}`]);
  await user.click(
    within(await screen.findByRole('dialog', { name: dialogName })).getByRole('link', {
      name: t('openChannel'),
    }),
  );
  await waitFor(() => {
    expect(direct.router.state.location.pathname).toBe(`/teams/channel/${OPEN}`);
  });
  act(() => {
    direct.router.history.back();
  });
  await waitFor(() => {
    expect(direct.router.state.location.pathname).toBe(`/chat/${DM}`);
  });
});

test('a direct chat and a channel of a team the client does not know have no details button', async () => {
  const { router } = renderApp(`/chat/${DM}`);
  const conversation = await screen.findByRole('main', { name: 'conversation' });
  expect(within(conversation).queryByRole('button', { name: tl('channelDetails') })).toBeNull();
  await act(() => router.navigate({ to: `/chat/${STRANGER}` as never }));
  await screen.findByRole('heading', { name: 'uzak' });
  expect(screen.queryByRole('button', { name: tl('channelDetails') })).toBeNull();
});
