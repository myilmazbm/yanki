// A mention of everyone is one word, held in one place (`src/text`, P20 (ha) 4): each place that
// shows a message as words shows it exactly as that word, in both languages, with one "@" (the
// picker shows the word itself; the others show the message, the token in it as the word).
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  RouterProvider,
} from '@tanstack/react-router';
import { cleanup, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { ChatClient, SearchPage as SearchAnswer } from '@yanki/core';
import { ChatClientProvider, DirectoryProvider } from '@yanki/hooks';
import { createTranslator } from '@yanki/i18n';
import type { Locale } from '@yanki/i18n';
import { setLocalePreference } from '@yanki/i18n/web';
import { VirtuosoMockContext } from 'react-virtuoso';
import { afterAll, afterEach, beforeAll, beforeEach, expect, test } from 'vitest';
import { ActivityPage } from '../../src/features/activity/ActivityPage.tsx';
import { Composer } from '../../src/features/composer/index.ts';
import { validateSearchParams } from '../../src/features/search/routes.ts';
import { SearchPage } from '../../src/features/search/SearchPage.tsx';
import { describe as describeNotification } from '../../src/features/settings/notifications.tsx';
import { settingsMessages } from '../../src/features/settings/messages.ts';
import { ConversationList } from '../../src/features/sidebar/ConversationList.tsx';
import { Body } from '../../src/features/timeline/Body.tsx';
import { textMessages } from '../../src/text/messages.ts';
import { plainText } from '../../src/text/plainText.ts';
import { UiProvider } from '../../src/ui/index.ts';
import * as nav from '../nav/fake-chat.ts';
import { renderAt } from '../teams/render.tsx';
import * as timeline from '../timeline/chat.tsx';

const BODY = '<@everyone> toplantı saat 10:00';
const EVERYONE = { userIds: [], everyone: true };

beforeAll(timeline.loadParts);
beforeEach(() => {
  window.scrollTo = () => undefined;
});
afterEach(cleanup);
afterAll(() => {
  setLocalePreference('system');
});

/** Each place, drawing `BODY` (a listed mention of everyone) and giving back what it shows. */
const PLACES: readonly (readonly [string, (locale: Locale) => Promise<string>])[] = [
  [
    'the timeline',
    async () => {
      const { container } = render(<Body body={BODY} mentions={EVERYONE} />, {
        wrapper: timeline.providers(new timeline.FakeChat()),
      });
      await screen.findByText(/toplantı/);
      return container.textContent;
    },
  ],
  [
    "the chat list's last line",
    async () => {
      const chat = new nav.FakeChat();
      chat.stored.set('a', [nav.message('a', 1, { body: BODY, mentions: EVERYONE })]);
      chat.put(nav.view('a', { lastMessageAt: 30, lastSeq: 1n, messagesVersion: 1 }));
      const root = createRootRoute();
      const conversation = createRoute({
        getParentRoute: () => root,
        path: 'chat/$conversationId',
        component: () => (
          <VirtuosoMockContext.Provider value={{ viewportHeight: 600, itemHeight: 60 }}>
            <ConversationList label="list" />
          </VirtuosoMockContext.Provider>
        ),
      });
      const router = createRouter({
        routeTree: root.addChildren([conversation]),
        history: createMemoryHistory({ initialEntries: ['/chat/a'] }),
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
      return (await screen.findByText(/toplantı/)).textContent;
    },
  ],
  [
    'the notification',
    (locale) => {
      const stored = nav.message('a', 1, { body: BODY, mentions: EVERYONE });
      const said = describeNotification(
        nav.view('a', { type: 'group', title: 'Satış' }),
        stored,
        () => ({ displayName: 'Kerem' }) as never,
        createTranslator(settingsMessages, locale),
        createTranslator(textMessages, locale)('everyone'),
        'full',
        plainText,
      );
      return Promise.resolve(said.body);
    },
  ],
  [
    'the activity line',
    async () => {
      const chat = new timeline.FakeChat();
      const stored = timeline.message(4, { body: BODY, mentions: EVERYONE });
      chat.activity = [
        {
          item: {
            messageId: stored.id,
            conversationId: timeline.CONVERSATION,
            seq: stored.seq,
            kind: 'everyone',
            senderId: timeline.OTHER,
            createdAt: stored.createdAt,
            order: 4,
          },
          message: timeline.viewOf(stored),
        },
      ];
      const root = createRootRoute();
      const activity = createRoute({
        getParentRoute: () => root,
        path: 'activity',
        component: ActivityPage,
      });
      const opened = createRoute({ getParentRoute: () => root, path: 'chat/$conversationId' });
      const router = createRouter({
        routeTree: root.addChildren([activity, opened]),
        history: createMemoryHistory({ initialEntries: ['/activity'] }),
      });
      render(<RouterProvider router={router} />, { wrapper: timeline.providers(chat) });
      const list = await screen.findByRole('list');
      return within(list).getByRole('listitem').textContent;
    },
  ],
  [
    "the composer's picker",
    async () => {
      const chat = new timeline.FakeChat();
      chat.patch({ type: 'group', role: 'member' });
      chat.members = [
        { userId: timeline.SELF, role: 'member' },
        { userId: timeline.OTHER, role: 'member' },
      ];
      render(<Composer conversationId={timeline.CONVERSATION} />, {
        wrapper: timeline.providers(chat),
      });
      await userEvent.setup().type(screen.getByRole('textbox'), '@');
      const option = await screen.findByRole('option', { name: /kanal|channel/ });
      return option.textContent;
    },
  ],
  [
    'the search snippet',
    async () => {
      const chat = new nav.FakeChat();
      chat.put(nav.view('a', { type: 'group', title: 'Satış' }));
      const answer: SearchAnswer = {
        results: [
          {
            messageId: 'm-a-1',
            conversationId: 'a',
            seq: 1n,
            senderId: nav.OTHER,
            createdAt: 1,
            snippet: BODY,
            highlights: [{ start: 12, end: 20 }],
          },
        ],
      };
      Object.assign(chat.client, {
        searchApi: { search: () => Promise.resolve(answer) },
      } satisfies Partial<ChatClient>);
      renderAt(chat, 'search', '/search', SearchPage, validateSearchParams);
      await userEvent.setup().type(await screen.findByRole('searchbox'), 'toplantı');
      return (await screen.findByRole('link', { name: /toplantı/ })).textContent;
    },
  ],
];

const CASES = PLACES.flatMap(([place, shown]) =>
  (['tr', 'en'] as const).map((locale) => ({ place, locale, shown })),
);

test.each(CASES)(
  '$place shows a mention of everyone as the one word ($locale)',
  async ({ locale, shown }) => {
    setLocalePreference(locale);
    const word = createTranslator(textMessages, locale)('everyone');
    const text = await shown(locale);
    expect(text).toContain(word);
    expect(text).not.toContain('@@');
    expect(text).not.toContain('<@everyone>');
  },
);
