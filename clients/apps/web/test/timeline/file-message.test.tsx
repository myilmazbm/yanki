// The web application at feature level 4 before its file interface exists (m4-level4): a file
// message, which this build cannot draw yet, is the existing "unsupported" row in the timeline,
// and a file message without a caption has a list line and a notification that are not empty.
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  RouterProvider,
} from '@tanstack/react-router';
import { cleanup, render, screen } from '@testing-library/react';
import type { StoredAttachment, StoredMessage } from '@yanki/core';
import { ChatClientProvider, DirectoryProvider } from '@yanki/hooks';
import { createTranslator } from '@yanki/i18n';
import { setLocalePreference } from '@yanki/i18n/web';
import { VirtuosoMockContext } from 'react-virtuoso';
import { afterAll, afterEach, beforeAll, beforeEach, expect, test, vi } from 'vitest';
import { describe as describeNotification } from '../../src/features/settings/TabNotifier.tsx';
import { settingsMessages } from '../../src/features/settings/messages.ts';
import { ConversationList } from '../../src/features/sidebar/ConversationList.tsx';
import { sidebarMessages } from '../../src/features/sidebar/messages.ts';
import { ConversationTimeline } from '../../src/features/timeline/index.ts';
import { timelineMessages } from '../../src/features/timeline/messages.ts';
import { textMessages } from '../../src/text/messages.ts';
import { UiProvider } from '../../src/ui/index.ts';
import * as nav from '../nav/fake-chat.ts';
import * as timeline from './chat.tsx';

/** `MessageKind.FILE` (docs/protocol.md "Dosya mesajı (T10)"). */
const FILE = 2;
const ATTACHMENT: StoredAttachment = {
  id: '0193a2b4-0000-7000-8000-0000000000f1',
  name: 'rapor.pdf',
  mediaType: 'application/pdf',
  size: 5,
  state: 1, // clean
};
const fileMessage = (patch: Partial<StoredMessage>): Partial<StoredMessage> => ({
  kind: FILE,
  body: '',
  attachments: [ATTACHMENT],
  ...patch,
});

beforeAll(timeline.loadParts);
beforeEach(() => {
  window.scrollTo = () => undefined;
  HTMLElement.prototype.scrollBy = () => undefined;
  HTMLElement.prototype.scrollTo = () => undefined;
  HTMLElement.prototype.scrollIntoView = () => undefined;
  vi.spyOn(document, 'hasFocus').mockReturnValue(true);
});
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});
afterAll(() => {
  setLocalePreference('system');
});

test.each(['tr', 'en'] as const)(
  'a file message is the unsupported row, its list line and notice are not empty (%s)',
  async (locale) => {
    setLocalePreference(locale);

    // The timeline: the row says this build cannot show it; the message keeps its place.
    const chat = new timeline.FakeChat();
    chat.add(timeline.message(1), timeline.message(2, fileMessage({})));
    render(<ConversationTimeline conversationId={timeline.CONVERSATION} />, {
      wrapper: timeline.providers(chat),
    });
    await screen.findByText('message 1');
    expect(
      screen.getByText(createTranslator(timelineMessages, locale)('unsupportedKind')),
    ).toBeTruthy();
    cleanup();

    // The chat list's last line.
    const list = new nav.FakeChat();
    list.stored.set('a', [nav.message('a', 1, fileMessage({}))]);
    list.put(nav.view('a', { lastMessageAt: 30, lastSeq: 1n, messagesVersion: 1 }));
    const root = createRootRoute();
    const opened = createRoute({
      getParentRoute: () => root,
      path: 'chat/$conversationId',
      component: () => (
        <VirtuosoMockContext.Provider value={{ viewportHeight: 600, itemHeight: 60 }}>
          <ConversationList label="list" />
        </VirtuosoMockContext.Provider>
      ),
    });
    const router = createRouter({
      routeTree: root.addChildren([opened]),
      history: createMemoryHistory({ initialEntries: ['/chat/a'] }),
    });
    render(
      <UiProvider>
        <ChatClientProvider client={list.client}>
          <DirectoryProvider cache={list.directory}>
            <RouterProvider router={router} />
          </DirectoryProvider>
        </ChatClientProvider>
      </UiProvider>,
    );
    expect(
      await screen.findByText(createTranslator(sidebarMessages, locale)('previewUnknown')),
    ).toBeTruthy();

    // The notification, in a direct conversation and in a group.
    const t = createTranslator(settingsMessages, locale);
    const notice = (type: 'dm' | 'group', body: string): string =>
      describeNotification(
        nav.view('a', { type, title: 'Satış' }),
        nav.message('a', 1, fileMessage({ body })),
        () => ({ displayName: 'Kerem' }) as never,
        t,
        createTranslator(textMessages, locale)('everyone'),
        'full',
      ).body;
    expect(notice('dm', '')).toBe(t('notifyNewMessage'));
    expect(notice('group', '')).toBe(
      t('notifySender', { name: 'Kerem', text: t('notifyNewMessage') }),
    );
    // A caption is the text, as for any message.
    expect(notice('dm', 'son hâli')).toBe('son hâli');
  },
);
