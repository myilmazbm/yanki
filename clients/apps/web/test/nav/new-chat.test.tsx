// The people picker: one directory request per typing pause, an existing direct conversation is
// opened without a request, a group retried after a lost answer keeps its idempotency key.
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  RouterProvider,
} from '@tanstack/react-router';
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { ChatClientProvider, DirectoryProvider } from '@yanki/hooks';
import { createTranslator } from '@yanki/i18n';
import { afterEach, beforeEach, expect, test } from 'vitest';
import { peopleMessages } from '../../src/features/people/messages.ts';
import { NewChatPage } from '../../src/features/people/NewChatPage.tsx';
import { UiProvider } from '../../src/ui/index.ts';
import { FakeChat, OTHER, view } from './fake-chat.ts';

const t = createTranslator(peopleMessages, 'tr');
const THIRD = '0193a2b4-0000-7000-8000-00000000000c';

beforeEach(() => {
  window.scrollTo = () => undefined;
});
afterEach(cleanup);

function renderPage(chat: FakeChat) {
  const root = createRootRoute();
  const page = createRoute({
    getParentRoute: () => root,
    path: 'chat/new',
    component: NewChatPage,
  });
  const opened = createRoute({
    getParentRoute: () => root,
    path: 'chat/$conversationId',
    component: () => <p>opened</p>,
  });
  const router = createRouter({
    routeTree: root.addChildren([page, opened]),
    history: createMemoryHistory({ initialEntries: ['/chat/new'] }),
  });
  render(
    <UiProvider>
      <ChatClientProvider client={chat.client}>
        <DirectoryProvider cache={chat.directory}>
          <RouterProvider router={router} />
        </DirectoryProvider>
      </ChatClientProvider>
    </UiProvider>,
  );
  return router;
}

test('typing searches once per pause; an existing direct conversation opens without a request', async () => {
  const user = userEvent.setup();
  const chat = new FakeChat();
  chat.put(view('existing', { type: 'dm', dmPeerId: OTHER }));
  chat.searchResult = [{ id: OTHER, displayName: 'Ayşe Yılmaz', active: true }];
  const router = renderPage(chat);

  await user.type(await screen.findByRole('combobox', { name: t('searchLabel') }), 'ayşe');
  await screen.findByRole('option', { name: /Ayşe Yılmaz/ });
  expect(chat.searches).toEqual(['ayşe']);
  // The answer filled the directory cache for every screen.
  expect(chat.directory.get(OTHER)?.displayName).toBe('Ayşe Yılmaz');

  await user.keyboard('{Enter}');
  await user.click(screen.getByRole('button', { name: t('startChat') }));
  await screen.findByText('opened');
  expect(router.state.location.pathname).toBe('/chat/existing');
  expect(chat.dmRequests).toEqual([]);
});

test('below feature level 3 the search is off with its reason, not an error', async () => {
  const chat = new FakeChat();
  chat.publish({ featureLevel: 2 });
  renderPage(chat);
  const field = await screen.findByRole('combobox', { name: t('searchLabel') });
  expect((field as HTMLInputElement).disabled).toBe(true);
  expect(screen.getByText(t('unavailable'))).toBeTruthy();
});

test('with no level known yet the search waits without claiming the server is old', async () => {
  const chat = new FakeChat();
  chat.publish({ featureLevel: 0, featureLevelKnown: false });
  renderPage(chat);
  const field = await screen.findByRole('combobox', { name: t('searchLabel') });
  expect((field as HTMLInputElement).disabled).toBe(true);
  expect(screen.queryByText(t('unavailable'))).toBeNull();
  act(() => {
    chat.publish({ featureLevel: 3, featureLevelKnown: true });
  });
  expect((field as HTMLInputElement).disabled).toBe(false);
});

test('a group retried after a lost answer keeps its idempotency key', async () => {
  const user = userEvent.setup();
  const chat = new FakeChat();
  chat.searchResult = [
    { id: OTHER, displayName: 'Ayşe Yılmaz', active: true },
    { id: THIRD, displayName: 'Ali Demir', active: true },
  ];
  renderPage(chat);
  await user.type(await screen.findByRole('combobox', { name: t('searchLabel') }), 'a');
  await user.click(await screen.findByRole('option', { name: /Ayşe Yılmaz/ }));
  await user.click(screen.getByRole('option', { name: /Ali Demir/ }));
  await user.type(screen.getByRole('textbox', { name: t('groupName') }), 'Proje');
  const create = screen.getByRole('button', { name: t('createGroup') });
  await user.click(create);
  await screen.findByText(t('startFailed'));
  await user.click(create);
  await waitFor(() => {
    expect(chat.groupRequests).toHaveLength(2);
  });
  const [first, second] = chat.groupRequests;
  expect(first?.requestId).toBeDefined();
  expect(second?.requestId).toBe(first?.requestId);
  expect(first?.members).toEqual([OTHER, THIRD]);
  expect(first?.title).toBe('Proje');
});

test('"start a meeting" is there only where calls are announced, and opens the create form in place', async () => {
  const user = userEvent.setup();
  const chat = new FakeChat();
  type Welcome = NonNullable<typeof chat.welcome>;
  // Level 5 without a media node: not announced, as the conversation header's call button.
  chat.welcome = { featureLevel: 5, limits: { callsEnabled: false } } as Welcome;
  chat.publish({ featureLevel: 5 });
  const router = renderPage(chat);
  await screen.findByRole('combobox', { name: t('searchLabel') });
  expect(screen.queryByRole('button', { name: t('startMeeting') })).toBeNull();

  // Announced (a new Welcome; the store re-renders the page).
  chat.welcome = { featureLevel: 5, limits: { callsEnabled: true } } as Welcome;
  act(() => {
    chat.publish({ connection: 'reconnecting' });
  });
  act(() => {
    chat.publish({ connection: 'open' });
  });
  const left: string[] = [];
  const note = (): void => {
    left.push(window.sessionStorage.getItem('yanki.meet') ?? '');
  };
  addEventListener('yanki.meet', note);
  try {
    await screen.findByRole('button', { name: t('startMeeting') });
    // Reconnecting (no Welcome known): the last answer stays, as the header's call button keeps it.
    chat.welcome = null;
    act(() => {
      chat.publish({ connection: 'reconnecting' });
    });
    await user.click(screen.getByRole('button', { name: t('startMeeting') }));
  } finally {
    removeEventListener('yanki.meet', note);
    window.sessionStorage.clear();
  }
  // Left for the calls chunk, which opens the create form; the address stays.
  expect(left).toEqual(['/meet']);
  expect(router.state.location.pathname).toBe('/chat/new');
});
