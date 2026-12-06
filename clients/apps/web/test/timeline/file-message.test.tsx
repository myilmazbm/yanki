// A file message outside its tiles (m4-web-files): the timeline draws it (its caption, if any, and
// its files; never the "unsupported" row), and the chat list's last line and the notification name
// its files, then its caption.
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
import { attachmentListPart } from '../../src/files/box.tsx';
import { describe as describeNotification } from '../../src/features/settings/notifications.tsx';
import { settingsMessages } from '../../src/features/settings/messages.ts';
import { ConversationList } from '../../src/features/sidebar/ConversationList.tsx';
import { sidebarMessages } from '../../src/features/sidebar/messages.ts';
import { ConversationTimeline } from '../../src/features/timeline/index.ts';
import { timelineMessages } from '../../src/features/timeline/messages.ts';
import { viewMessages } from '../../src/files/view/messages.ts';
import { textMessages } from '../../src/text/messages.ts';
import { fileLine, plainText } from '../../src/text/plainText.ts';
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

beforeAll(async () => {
  await timeline.loadParts();
  await attachmentListPart.preload();
});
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
  'a file message is drawn with its files; its list line and notice name them (%s)',
  async (locale) => {
    setLocalePreference(locale);
    const words = createTranslator(textMessages, locale);

    // The timeline: the file's tile (name, state), no "unsupported" row.
    const chat = new timeline.FakeChat();
    chat.add(timeline.message(1), timeline.message(2, fileMessage({})));
    render(<ConversationTimeline conversationId={timeline.CONVERSATION} />, {
      wrapper: timeline.providers(chat),
    });
    await screen.findByText('message 1');
    expect(await screen.findByText('rapor.pdf')).toBeTruthy();
    expect(screen.getByText(createTranslator(viewMessages, locale)('clean'))).toBeTruthy();
    expect(
      screen.queryByText(createTranslator(timelineMessages, locale)('unsupportedKind')),
    ).toBeNull();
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
    expect(await screen.findByText(words('fileOne', { name: 'rapor.pdf' }))).toBeTruthy();
    expect(
      screen.queryByText(createTranslator(sidebarMessages, locale)('previewUnknown')),
    ).toBeNull();

    // The notification, in a direct conversation and in a group, without and with a caption.
    const t = createTranslator(settingsMessages, locale);
    const notice = (type: 'dm' | 'group', body: string, files = [ATTACHMENT]): string =>
      describeNotification(
        nav.view('a', { type, title: 'Satış' }),
        nav.message('a', 1, fileMessage({ body, attachments: files })),
        () => ({ displayName: 'Kerem' }) as never,
        t,
        words('everyone'),
        'full',
        plainText,
        undefined,
        (attachments, caption) => fileLine(words, attachments, caption),
      ).body;
    const one = words('fileOne', { name: 'rapor.pdf' });
    expect(notice('dm', '')).toBe(one);
    expect(notice('group', '')).toBe(t('notifySender', { name: 'Kerem', text: one }));
    expect(notice('dm', 'son hâli')).toBe(`${one} · son hâli`);
    expect(notice('dm', '', [ATTACHMENT, { ...ATTACHMENT, id: 'x' }])).toBe(
      words('fileMany', { count: 2 }),
    );
  },
);
