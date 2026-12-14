// The call card (m5-web-card): the one message a conversation keeps of a call. Its short form in
// both languages for every kind and outcome (and the values this build does not know); the
// timeline's row (never "unsupported", the start time in the time's place, the sentence as the
// row's name), the deleted card and the row without a card; the chat list's last line and a
// thread's root; what the menu offers on a card; no notification for a card, one still for an
// ordinary message.
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  RouterProvider,
} from '@tanstack/react-router';
import { cleanup, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { ConversationView, StoredCallCard, StoredMessage } from '@yanki/core';
import { ChatClientProvider, DirectoryProvider } from '@yanki/hooks';
import { createFormatters, createTranslator } from '@yanki/i18n';
import { setLocalePreference } from '@yanki/i18n/web';
import { useState } from 'react';
import { VirtuosoMockContext } from 'react-virtuoso';
import { afterAll, afterEach, beforeAll, beforeEach, expect, test, vi } from 'vitest';
import type { TimelineEntry } from '../../src/data/index.ts';
import { ReactionBar, ReactionDetail } from '../../src/features/reactions/index.ts';
import { ReactButton } from '../../src/features/reactions/ReactButton.tsx';
import { MessageNotifier } from '../../src/features/settings/notifier.ts';
import { ConversationList } from '../../src/features/sidebar/ConversationList.tsx';
import { sidebarMessages } from '../../src/features/sidebar/messages.ts';
import ThreadPanel from '../../src/features/threads/ThreadPanel.tsx';
import { ThreadSummary } from '../../src/features/threads/index.ts';
import { ConversationTimeline, MessageSlotsContext } from '../../src/features/timeline/index.ts';
import type { MessageSlots } from '../../src/features/timeline/index.ts';
import { MessageList } from '../../src/features/timeline/MessageList.tsx';
import { timelineMessages } from '../../src/features/timeline/messages.ts';
import { textMessages } from '../../src/text/messages.ts';
import { callLine, durationText } from '../../src/text/callLine.ts';
import { UiProvider } from '../../src/ui/index.ts';
import * as nav from '../nav/fake-chat.ts';
import * as timeline from './chat.tsx';

/** `MessageKind.CALL`; `CallKind` and `CallOutcome` as `api/proto/yanki/v1/frames.proto` numbers them. */
const CALL = 3;
const DIRECT = 1;
const GROUP = 2;
const MEETING = 3;
const COMPLETED = 1;
const MISSED = 2;
const DECLINED = 3;
const CANCELLED = 4;
const FAILED = 5;

const CALL_ID = '0193a2b4-0000-7000-8000-0000000000aa';

function card(kind: number, outcome: number, durationSeconds?: number): StoredCallCard {
  return {
    callId: CALL_ID,
    kind,
    outcome,
    startedAt: timeline.T0,
    ...(durationSeconds === undefined ? {} : { durationSeconds }),
  };
}

const callMessage = (call: StoredCallCard | undefined): Partial<StoredMessage> => ({
  kind: CALL,
  body: '',
  ...(call === undefined ? {} : { call }),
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

/** Every kind and outcome, the values a later level may add, and the row without a card. */
const CASES: readonly {
  readonly card: StoredCallCard | undefined;
  readonly tr: readonly [string, string];
  readonly en: readonly [string, string];
}[] = [
  {
    card: card(DIRECT, COMPLETED, 754),
    tr: ['Arama, 12 dk. 34 sn.', 'Arama, 12 dakika 34 saniye'],
    en: ['Call, 12 min 34 sec', 'Call, 12 minutes 34 seconds'],
  },
  {
    card: card(GROUP, MISSED),
    tr: ['Arama, yanıtlanmadı', 'Arama, yanıtlanmadı'],
    en: ['Call, not answered', 'Call, not answered'],
  },
  {
    card: card(DIRECT, DECLINED),
    tr: ['Arama, reddedildi', 'Arama, reddedildi'],
    en: ['Call, declined', 'Call, declined'],
  },
  {
    card: card(DIRECT, CANCELLED),
    tr: ['Arama, arayan vazgeçti', 'Arama, arayan vazgeçti'],
    en: ['Call, the caller hung up', 'Call, the caller hung up'],
  },
  {
    card: card(GROUP, FAILED),
    tr: ['Arama, kurulamadı', 'Arama, kurulamadı'],
    en: ['Call, could not be set up', 'Call, could not be set up'],
  },
  {
    card: card(DIRECT, FAILED, 61),
    tr: ['Arama, 1 dk. 1 sn. sonra kesildi', 'Arama, 1 dakika 1 saniye sonra kesildi'],
    en: ['Call, cut off after 1 min 1 sec', 'Call, cut off after 1 minute 1 second'],
  },
  {
    card: card(MEETING, COMPLETED, 2700),
    tr: ['Toplantı, 45 dk.', 'Toplantı, 45 dakika'],
    en: ['Meeting, 45 min', 'Meeting, 45 minutes'],
  },
  // An outcome or a kind of a later level, and a row stored before the card field: a plain line.
  { card: card(MEETING, 0), tr: ['Toplantı', 'Toplantı'], en: ['Meeting', 'Meeting'] },
  { card: card(0, COMPLETED, 60), tr: ['Arama', 'Arama'], en: ['Call', 'Call'] },
  { card: card(DIRECT, 9), tr: ['Arama', 'Arama'], en: ['Call', 'Call'] },
  { card: undefined, tr: ['Arama', 'Arama'], en: ['Call', 'Call'] },
];

test.each(['tr', 'en'] as const)('the short form and the sentence of every card (%s)', (locale) => {
  const words = createTranslator(textMessages, locale);
  for (const { card: call, ...expected } of CASES) {
    expect([callLine(words, locale, call), callLine(words, locale, call, true)]).toEqual(
      expected[locale],
    );
  }
  // Durations: seconds under a minute, minutes and seconds, hours and minutes (the platform's units).
  const short = [0, 45, 60, 754, 3600, 3900, 7322].map((s) => durationText(locale, s));
  const long = [1, 3661].map((s) => durationText(locale, s, true));
  expect([...short, ...long]).toEqual(
    locale === 'tr'
      ? [
          '0 sn.',
          '45 sn.',
          '1 dk.',
          '12 dk. 34 sn.',
          '1 sa.',
          '1 sa. 5 dk.',
          '2 sa. 2 dk.',
          '1 saniye',
          '1 saat 1 dakika',
        ]
      : [
          '0 sec',
          '45 sec',
          '1 min',
          '12 min 34 sec',
          '1 hr',
          '1 hr 5 min',
          '2 hr 2 min',
          '1 second',
          '1 hour 1 minute',
        ],
  );
});

/**
 * The rows whose name (the text their `aria-labelledby` points at) starts with `start`. Read from the
 * label itself: jsdom's list is hidden while it measures, and a hidden label names nothing there.
 */
function rowsNamed(start: string): HTMLElement[] {
  return [...document.querySelectorAll<HTMLElement>('article[aria-labelledby]')].filter((row) =>
    (
      document.getElementById(row.getAttribute('aria-labelledby') ?? '')?.textContent ?? ''
    ).startsWith(start),
  );
}

/** The timeline with the slots a card's row and menu use. */
function Screen() {
  const [slots] = useState<MessageSlots>(() => ({
    Reactions: ReactionBar,
    ReactButton,
    ReactionDetail,
    ThreadSummary,
    openThread: () => undefined,
  }));
  return (
    <MessageSlotsContext value={slots}>
      <ConversationTimeline conversationId={timeline.CONVERSATION} />
    </MessageSlotsContext>
  );
}

test.each(['tr', 'en'] as const)(
  'the timeline draws each card as its line, a deleted one as deleted, never "unsupported" (%s)',
  async (locale) => {
    setLocalePreference(locale);
    const t = createTranslator(timelineMessages, locale);
    const chat = new timeline.FakeChat();
    chat.add(
      timeline.message(1),
      ...CASES.map((entry, index) => timeline.message(index + 2, callMessage(entry.card))),
      timeline.message(CASES.length + 2, { kind: CALL, body: '', deletedAt: timeline.T0 }),
      // A meeting that began the day before its card was written.
      timeline.message(
        CASES.length + 3,
        callMessage({ ...card(MEETING, COMPLETED, 60), startedAt: timeline.T0 - 86_400_000 }),
      ),
    );
    render(<Screen />, { wrapper: timeline.providers(chat) });
    await screen.findByText('message 1');
    for (const entry of CASES) {
      const [shown, spoken] = entry[locale];
      // The eye's line, and the row named by the sentence first.
      expect(screen.getAllByText(shown, { selector: '[aria-hidden]' }).length).toBeGreaterThan(0);
      expect(rowsNamed(`${spoken}, `).length).toBeGreaterThan(0);
    }
    expect(screen.getByText(t('deleted'))).toBeTruthy();
    expect(screen.queryByText(t('unsupportedKind'))).toBeNull();

    // The time in the row's header is when the call started, not when its card was written.
    const first = rowsNamed(`${CASES[0]?.[locale][1] ?? '-'}, `)[0];
    expect(first?.querySelector('time')?.getAttribute('dateTime')).toBe(
      new Date(timeline.T0).toISOString(),
    );
    // The sentence is heard once, as the row's name; the line is for the eye.
    expect(screen.queryByText(CASES[0]?.[locale][1] ?? '-')).toBeNull();
    // A call that began on another day than the one its row sits under says which day.
    const before = rowsNamed(`${locale === 'tr' ? 'Toplantı, 1 dakika' : 'Meeting, 1 minute'}, `);
    expect(before.at(-1)?.querySelector('time')?.textContent).toBe(
      createFormatters(locale).dateTime(timeline.T0 - 86_400_000),
    );
    // A card holds its call's id where a "call back" action attaches; an old row holds none.
    expect(first?.querySelector('[data-call-card]')?.getAttribute('data-call-card')).toBe(CALL_ID);
  },
);

test('the menu of an own card offers what the server accepts: no edit', async () => {
  setLocalePreference('en');
  const user = userEvent.setup();
  const chat = new timeline.FakeChat();
  chat.add(
    timeline.message(1, { ...callMessage(card(DIRECT, COMPLETED, 60)), senderId: timeline.SELF }),
  );
  render(<Screen />, { wrapper: timeline.providers(chat) });
  await screen.findAllByText('Call, 1 min');
  const row = rowsNamed('Call, 1 minute, ')[0];
  if (row === undefined) throw new Error('no card row');
  await user.hover(row);
  expect(
    await within(row).findByRole('button', { name: 'Add reaction', hidden: true }),
  ).toBeTruthy();
  expect(within(row).getByRole('button', { name: 'Reply in thread', hidden: true })).toBeTruthy();
  const more = within(row).getByRole('button', { name: 'More actions', hidden: true });
  more.focus();
  await user.keyboard('{Enter}');
  await screen.findByRole('menuitem', { name: 'Copy link to message' });
  expect(screen.getByRole('menuitem', { name: 'Delete' })).toBeTruthy();
  expect(screen.queryByRole('menuitem', { name: /^Edit$|time to edit/ })).toBeNull();
});

test.each(['tr', 'en'] as const)(
  "the chat list's last line and a thread's root show the card's short form (%s)",
  async (locale) => {
    setLocalePreference(locale);
    const words = createTranslator(textMessages, locale);
    const missed = card(GROUP, MISSED);

    // The list: the card's line with no sender in front (it tells about the call).
    const list = new nav.FakeChat();
    list.stored.set('a', [nav.message('a', 1, callMessage(missed))]);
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
    expect(await screen.findByText(callLine(words, locale, missed))).toBeTruthy();
    expect(
      screen.queryByText(createTranslator(sidebarMessages, locale)('previewUnknown')),
    ).toBeNull();
    cleanup();

    // A thread whose root is a card: the root row reads as the card.
    const chat = new timeline.FakeChat();
    const rootCard = timeline.message(5, callMessage(card(DIRECT, COMPLETED, 754)));
    chat.add(rootCard, timeline.message(6, { parentId: rootCard.id }));
    chat.viewPatches.set(rootCard.id, { thread: { replyCount: 1, lastReplySeq: 6n } });
    render(
      <ThreadPanel
        conversationId={timeline.CONVERSATION}
        rootId={rootCard.id}
        onClose={() => undefined}
        renderList={(entries: readonly TimelineEntry[], label: string) => (
          <MessageList entries={entries} label={label} />
        )}
        composer={null}
      />,
      { wrapper: timeline.providers(chat) },
    );
    await screen.findByText('message 6');
    expect(
      screen.getByText(CASES[0]?.[locale][0] ?? '-', { selector: '[aria-hidden]' }),
    ).toBeTruthy();
  },
);

test('a card raises no notification; an ordinary message still does', async () => {
  const stored = new Map<string, StoredMessage[]>([
    ['card', [nav.message('card', 1), nav.message('card', 2, callMessage(card(DIRECT, MISSED)))]],
    ['text', [nav.message('text', 1), nav.message('text', 2)]],
  ]);
  const shown: [string, bigint][] = [];
  const notifier = new MessageNotifier({
    listMessages: (id, query) => {
      let all = stored.get(id) ?? [];
      const before = query.beforeSeq;
      if (before !== undefined) all = all.filter((m) => m.seq < before);
      return Promise.resolve(all.slice(Math.max(0, all.length - query.limit)));
    },
    selfId: () => nav.SELF,
    allowed: () => true,
    viewing: () => false,
    show: (view: ConversationView, message: StoredMessage) => {
      shown.push([view.id, message.seq]);
    },
  });
  const start = [nav.view('card', { lastSeq: 1n }), nav.view('text', { lastSeq: 1n })];
  notifier.update(start);
  notifier.update(start.map((view) => ({ ...view, lastSeq: 2n })));
  await new Promise((resolve) => setTimeout(resolve, 0));
  expect(shown).toEqual([['text', 2n]]);
});
