// The conversation list under a stream of messages: the order is the store's, a message re-draws
// its own row only (also when it moves the row up), the unread count is the view's.
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  RouterProvider,
} from '@tanstack/react-router';
import { act, cleanup, render, screen, within } from '@testing-library/react';
import { ChatClientProvider, DirectoryProvider } from '@yanki/hooks';
import { createTranslator } from '@yanki/i18n';
import { VirtuosoMockContext } from 'react-virtuoso';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import type * as DataIndex from '../../src/data/index.ts';
import { ConversationList } from '../../src/features/sidebar/ConversationList.tsx';
import { sidebarMessages } from '../../src/features/sidebar/messages.ts';
import { registerConnectionSource } from '../../src/platform/connection.ts';
import type { ConnectionState } from '../../src/platform/connection.ts';
import { UiProvider } from '../../src/ui/index.ts';
import { FakeChat, message, SELF, view } from './fake-chat.ts';

type DataModule = typeof DataIndex;

const renders = new Map<string, number>();

vi.mock('../../src/data/index.ts', async (importOriginal) => {
  const actual = await importOriginal<DataModule>();
  return {
    ...actual,
    useConversation: (id: string | undefined) => {
      if (id !== undefined) renders.set(id, (renders.get(id) ?? 0) + 1);
      return actual.useConversation(id);
    },
  };
});

const t = createTranslator(sidebarMessages, 'tr');

beforeEach(() => {
  renders.clear();
  window.scrollTo = () => undefined;
});
afterEach(cleanup);

function renderList(chat: FakeChat, path: string) {
  const root = createRootRoute();
  const conversation = createRoute({
    getParentRoute: () => root,
    path: 'chat/$conversationId',
    component: () => (
      <VirtuosoMockContext.Provider value={{ viewportHeight: 600, itemHeight: 60 }}>
        <ConversationList label={t('listLabel')} />
      </VirtuosoMockContext.Provider>
    ),
  });
  const router = createRouter({
    routeTree: root.addChildren([conversation]),
    history: createMemoryHistory({ initialEntries: [path] }),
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
}

/** The conversation ids in the order the rows are drawn (`Group <id>` is each row's name). */
function rowNames(): string[] {
  return screen
    .getAllByRole('listitem')
    .map(
      (item) =>
        /Group (\w)/.exec(within(item).getAllByRole('link').at(0)?.textContent ?? '')?.[1] ?? '',
    );
}

test('a message re-draws its own row only and moves it to the top', async () => {
  const chat = new FakeChat();
  chat.put(view('a', { lastMessageAt: 30 }));
  chat.put(view('b', { lastMessageAt: 20 }));
  chat.put(view('c', { lastMessageAt: 10 }));
  renderList(chat, '/chat/a');
  await screen.findByRole('list', { name: t('listLabel') });
  expect(rowNames()).toEqual(['a', 'b', 'c']);
  const before = new Map(renders);

  // `c` gets a message: it moves to the top; `a` and `b` are not drawn again.
  act(() => {
    chat.patch('c', { lastMessageAt: 40, lastSeq: 1n, unread: 1n, messagesVersion: 1 });
  });
  expect(rowNames()).toEqual(['c', 'a', 'b']);
  expect(renders.get('a')).toBe(before.get('a'));
  expect(renders.get('b')).toBe(before.get('b'));
  expect(renders.get('c')).toBeGreaterThan(before.get('c') ?? 0);
  const [first] = screen.getAllByRole('listitem');
  expect(first?.textContent).toContain(t('unread', { count: 1 }));

  // Presence and another message in `c` (already first): still only `c`.
  const afterMove = new Map(renders);
  act(() => {
    chat.publish({ presence: new Map([['someone', true]]) });
    chat.patch('c', { lastMessageAt: 41, lastSeq: 2n, unread: 2n, messagesVersion: 2 });
  });
  expect(renders.get('a')).toBe(afterMove.get('a'));
  expect(renders.get('b')).toBe(afterMove.get('b'));
  expect(screen.getAllByRole('listitem').at(0)?.textContent).toContain(t('unread', { count: 2 }));
});

/** Each drawn row's place as it tells it: `posinset/setsize`. */
function places(): string[] {
  return screen
    .getAllByRole('listitem')
    .map(
      (item) =>
        `${item.getAttribute('aria-posinset') ?? '?'}/${item.getAttribute('aria-setsize') ?? '?'}`,
    );
}

test('each row says its place in the whole list, also when only some rows are drawn and after a reorder', async () => {
  const chat = new FakeChat();
  // Fifteen conversations; the viewport (600 px, 60 px rows) draws only the first of them.
  'abcdefghijklmno'.split('').forEach((id, index) => {
    chat.put(view(id, { lastMessageAt: 100 - index }));
  });
  renderList(chat, '/chat/a');
  await screen.findByRole('list', { name: t('listLabel') });
  const drawn = places();
  expect(drawn.length).toBeLessThan(15);
  expect(drawn).toEqual(drawn.map((_, index) => `${String(index + 1)}/15`));

  // `c` moves to the top and a sixteenth conversation arrives at the end.
  act(() => {
    chat.patch('c', { lastMessageAt: 200 });
    chat.put(view('p', { lastMessageAt: 1 }));
  });
  expect(rowNames().slice(0, 3)).toEqual(['c', 'a', 'b']);
  expect(places().slice(0, 3)).toEqual(['1/16', '2/16', '3/16']);
});

test('the list is one tab stop and the arrow keys move between conversations', async () => {
  const chat = new FakeChat();
  chat.put(view('a', { lastMessageAt: 30 }));
  chat.put(view('b', { lastMessageAt: 20, muted: true, unread: 3n }));
  renderList(chat, '/chat/a');
  await screen.findByRole('list', { name: t('listLabel') });
  const links = screen.getAllByRole('link');
  const [a, b] = links;
  expect(a?.tabIndex).toBe(0);
  expect(b?.tabIndex).toBe(-1);
  act(() => {
    a?.focus();
  });
  const { default: userEvent } = await import('@testing-library/user-event');
  await userEvent.keyboard('{ArrowDown}');
  expect(document.activeElement).toBe(b);
  // Muted and unread are said in text, not by colour alone.
  expect(b?.textContent).toContain(t('muted'));
  expect(b?.textContent).toContain(t('unread', { count: 3 }));
});

test("the last line is the message's view: an own edit or delete in the queue shows at once", async () => {
  const chat = new FakeChat();
  const mine = message('a', 1, { senderId: SELF, body: 'first text' });
  chat.stored.set('a', [mine, message('a', 2, { parentId: mine.id, body: 'a reply' })]);
  chat.put(view('a', { lastMessageAt: 30, lastSeq: 2n, messagesVersion: 1 }));
  renderList(chat, '/chat/a');
  await screen.findByText(/first text/);
  // The edit is queued: the pending layer changes the view and the conversation's version.
  chat.layers.set(mine.id, { displayBody: 'second text', pending: ['edit'] });
  act(() => {
    chat.patch('a', { messagesVersion: 2 });
  });
  await screen.findByText(/second text/);
  chat.layers.set(mine.id, { pending: ['delete'] });
  act(() => {
    chat.patch('a', { messagesVersion: 3 });
  });
  await screen.findByText(t('previewDeleted'));
  // The thread reply is not the conversation's last line.
  expect(screen.queryByText(/a reply/)).toBeNull();
});

test('an own send in the queue: "queued" while not connected, "sending" while connected', async () => {
  let state: ConnectionState = 'offline';
  const listeners = new Set<() => void>();
  const unregister = registerConnectionSource({
    getState: () => state,
    subscribe: (listener) => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
  });
  const set = (next: ConnectionState): void => {
    state = next;
    act(() => {
      for (const listener of listeners) listener();
    });
  };
  try {
    const chat = new FakeChat();
    const entry = {
      clientMsgId: 'c-1',
      conversationId: 'a',
      body: 'written offline',
      metadata: '',
      createdAt: 10,
      order: 1,
      state: 'pending' as const,
    };
    chat.put(view('a', { lastMessageAt: 30, outbox: [entry] }));
    renderList(chat, '/chat/a');
    // The bubble says "will be sent when the connection is back"; the row says the same state.
    await screen.findByText(t('previewQueued', { text: 'written offline' }));
    set('connecting');
    expect(screen.getByText(t('previewQueued', { text: 'written offline' }))).toBeDefined();
    set('online');
    await screen.findByText(t('previewPending', { text: 'written offline' }));
    act(() => {
      chat.patch('a', { outbox: [{ ...entry, state: 'failed' }] });
    });
    await screen.findByText(t('previewFailed', { text: 'written offline' }));
  } finally {
    unregister();
  }
});
