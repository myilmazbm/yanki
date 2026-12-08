// The timeline against a hand-driven client: where it opens, what it reports as seen, what a new
// message re-renders, the row states and the jump to a `seq`.
import { act, cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { VirtuosoMockContext } from 'react-virtuoso';
import { afterEach, beforeAll, beforeEach, expect, test, vi } from 'vitest';
import { registerConnectionSource } from '../../src/platform/connection.ts';
import { parseBody } from '../../src/text/format.ts';
import type * as ParseModule from '../../src/text/format.ts';
import { Composer } from '../../src/features/composer/index.ts';
import {
  ConversationHeader,
  ConversationTimeline,
  TypingIndicator,
} from '../../src/features/timeline/index.ts';
import {
  CONVERSATION,
  FakeChat,
  message,
  OTHER,
  OTHER_CONVERSATION,
  pendingSend,
  providers,
  SELF,
  loadParts,
} from './chat.tsx';

// The lazy parts are loaded before any test renders one.
beforeAll(loadParts);

vi.mock('../../src/text/format.ts', async (original) => {
  const actual = await original<typeof ParseModule>();
  return { ...actual, parseBody: vi.fn(actual.parseBody) };
});

const parses = vi.mocked(parseBody);

beforeEach(() => {
  // jsdom does not scroll; the list calls these.
  HTMLElement.prototype.scrollBy = () => undefined;
  HTMLElement.prototype.scrollTo = () => undefined;
  // The page is readable: seen messages move the read cursor.
  vi.spyOn(document, 'hasFocus').mockReturnValue(true);
  parses.mockClear();
});
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

function messages(from: number, to: number) {
  return Array.from({ length: to - from + 1 }, (_, index) => message(from + index));
}

/**
 * The time limit of the tests that open a window far from the newest messages of a long
 * conversation. Their work is heavy, not a wait: in the tall viewport of `providers` every row the
 * window holds is in view, so the list pages on until the conversation's start (some ten loads,
 * each drawing about 143 rows again). What each of their waits waits for comes once that drawing is
 * done; a slow machine needs more than the library's one second for the drawing still left when a
 * wait begins (the read cursor of "opening far behind" moves 150 ms after the last load is drawn).
 * Two of them wait for the paging to end on purpose: "opening far behind" checks that the window is
 * still bounded once its first row is drawn, and "a jump outside the held window" checks the
 * untouched read cursor only after it (checked while the list still pages, it proves nothing).
 * Measured on 2026-12-08, each test alone on one processor of the development machine slowed by a
 * CPU cap, while another package's suite ran: the jump test, the longest, at most 5.5 s at full
 * speed (100 runs), 7.1 s at a half, 27 s at a quarter, 33 s at an eighth; the other two at most
 * 13.5 s at a quarter and 28.5 s at an eighth. The CI runner is about this processor at a half to a
 * quarter (it took 1.9 to 5.4 s for the earlier forms of these tests), so the limit holds, with
 * room, on a machine twice as slow as the runner at its slowest.
 */
const LONG_WINDOW = { timeout: 60_000 };

test('opens at the newest message, reports it seen; a new message renders only its own row', async () => {
  const chat = new FakeChat();
  chat.add(...messages(1, 30));
  render(
    <>
      <ConversationTimeline conversationId={CONVERSATION} />
      <TypingIndicator conversationId={CONVERSATION} />
    </>,
    { wrapper: providers(chat) },
  );
  await screen.findByText('message 30');
  // One tab stop: the feed (the kit's list movement), not also the scroller around it.
  expect(document.querySelector('[data-virtuoso-scroller]')?.getAttribute('tabindex')).toBe('-1');
  expect(screen.getByRole('feed', { hidden: true }).getAttribute('tabindex')).toBe('0');
  await waitFor(() => {
    expect(chat.reads.at(-1)).toBe(30n);
  });
  // The directory answered: names are drawn.
  await screen.findAllByText('Name 0b');

  parses.mockClear();
  act(() => {
    chat.add(message(31));
  });
  await screen.findByText('message 31');
  // One body parsed: the new row. The rows above kept their entries and did not render again.
  expect(parses).toHaveBeenCalledTimes(1);
  await waitFor(() => {
    expect(chat.reads.at(-1)).toBe(31n);
  });

  parses.mockClear();
  act(() => {
    chat.publish({ typing: new Map([[CONVERSATION, [OTHER]]]) });
  });
  await screen.findByText(/is typing|yazıyor/);
  expect(parses).not.toHaveBeenCalled();
});

test('row states: own pending and failed sends, deleted messages, an unknown kind', async () => {
  const chat = new FakeChat();
  chat.add(
    message(1, { senderId: SELF, body: 'mine' }),
    message(2, { body: '', deletedAt: 1 }),
    message(3, { body: '', deletedAt: 1, deletedByModerator: true }),
    message(4, { body: 'from the future', kind: 7 }),
  );
  chat.patch({
    outbox: [
      pendingSend('a', { body: 'queued', order: 1 }),
      pendingSend('b', {
        body: 'refused',
        order: 2,
        state: 'failed',
        error: 'ERROR_CODE_FORBIDDEN',
      }),
    ],
  });
  render(<ConversationTimeline conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  await screen.findByText('queued');
  expect(screen.getByText(/^(Sending|Gönderiliyor)$/)).toBeDefined();
  expect(
    screen.getByText(/not sent: you may not write|gönderilemedi: bu konuşmaya/i),
  ).toBeDefined();
  expect(screen.getByText(/^(Send again|Yeniden gönder)$/)).toBeDefined();
  expect(screen.getByText(/this message was deleted|bu mesaj silindi/i)).toBeDefined();
  expect(screen.getByText(/removed by a moderator|yönetici tarafından/i)).toBeDefined();
  expect(screen.getByText(/kind of message cannot|mesaj türü/i)).toBeDefined();
  expect(screen.queryByText('from the future')).toBeNull();
});

test('a send waiting for the connection can be given up: the client deletes it by its clientMsgId', async () => {
  const user = userEvent.setup();
  const undo = registerConnectionSource({
    getState: () => 'offline',
    subscribe: () => () => undefined,
  });
  try {
    const chat = new FakeChat();
    chat.add(message(1));
    chat.patch({ outbox: [pendingSend('a', { body: 'yanlış kişiye', transmitted: false })] });
    render(<ConversationTimeline conversationId={CONVERSATION} />, { wrapper: providers(chat) });
    await screen.findByText('yanlış kişiye');
    expect(
      screen.getByText(
        /^(Will be sent when the connection is back|Bağlantı gelince gönderilecek)$/,
      ),
    ).toBeDefined();
    // By its text: the virtual list draws rows hidden from the tree until they are measured.
    await user.click(screen.getByText(/^(Cancel|Vazgeç)$/));
    expect(chat.changes).toEqual([['delete', 'a', '']]);
    // The engine removes the entry that never left (rule 3): the row goes with it.
    chat.patch({ outbox: [] });
    await waitFor(() => {
      expect(screen.queryByText('yanlış kişiye')).toBeNull();
    });
  } finally {
    undo();
  }
});

test('a give-up whose frame had already left says the delete waits, also when the row is drawn again', async () => {
  const user = userEvent.setup();
  const undo = registerConnectionSource({
    getState: () => 'connecting',
    subscribe: () => () => undefined,
  });
  try {
    const chat = new FakeChat();
    chat.add(message(1));
    // The row was drawn before the reconnect marked the send transmitted.
    const entry = pendingSend('a', { body: 'yanlış kişiye', transmitted: false });
    chat.patch({ outbox: [entry] });
    // What the client holds after the delete: the send, with a delete queued behind it.
    let deleteQueued = false;
    chat.client.messageView = () =>
      Promise.resolve(
        deleteQueued
          ? {
              conversationId: CONVERSATION,
              clientMsgId: 'a',
              displayBody: entry.body,
              displayReactions: [],
              myReactions: new Map(),
              pending: ['send', 'delete'],
              failed: false,
            }
          : undefined,
      );
    const deleteMessage = chat.client.deleteMessage.bind(chat.client);
    chat.client.deleteMessage = (id, ref) => {
      deleteQueued = true;
      return deleteMessage(id, ref);
    };
    const first = render(<ConversationTimeline conversationId={CONVERSATION} />, {
      wrapper: providers(chat),
    });
    await screen.findByText('yanlış kişiye');
    await user.click(screen.getByText(/^(Cancel|Vazgeç)$/));
    const waits = /^(Will be deleted when the connection is back|Bağlantı gelince silinecek)$/;
    await waitFor(() => {
      expect(document.querySelector('[data-announcer="polite"]')?.textContent).toMatch(waits);
    });
    const row = (): HTMLElement => {
      const article = screen.getByText('yanlış kişiye').closest('article');
      if (article === null) throw new Error('the queued row has no article');
      return article;
    };
    expect(within(row()).getByText(waits)).toBeDefined();

    // Drawn again (a switch, a scroll, a reload): the queued delete is read, not forgotten.
    first.unmount();
    render(<ConversationTimeline conversationId={CONVERSATION} />, { wrapper: providers(chat) });
    await screen.findByText('yanlış kişiye');
    await within(row()).findByText(waits);
    expect(within(row()).queryByText(/^(Cancel|Vazgeç)$/)).toBeNull();
  } finally {
    undo();
  }
});

test('a conversation with unread messages opens at the first one, under the divider', async () => {
  const chat = new FakeChat();
  chat.add(...messages(1, 40));
  chat.patch({ lastReadSeq: 25n, unread: 15n });
  render(<ConversationTimeline conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  const divider = await screen.findByRole('separator', {
    name: /new messages|yeni mesajlar/i,
    hidden: true,
  });
  // The divider sits in the row of the first unread message.
  expect(divider.closest('[data-seq]')?.getAttribute('data-seq')).toBe('26');
});

test('switching keeps nothing of the previous conversation: its own first unread message', async () => {
  const chat = new FakeChat();
  chat.add(...messages(1, 40));
  chat.patch({ lastReadSeq: 25n, unread: 15n });
  chat.add(
    ...Array.from({ length: 60 }, (_, index) =>
      message(index + 1, {
        conversationId: OTHER_CONVERSATION,
        id: `0193a2b4-0000-7000-9000-1${String(index + 1).padStart(11, '0')}`,
      }),
    ),
  );
  chat.patch({ lastReadSeq: 50n, unread: 10n }, OTHER_CONVERSATION);
  const { rerender } = render(<ConversationTimeline conversationId={CONVERSATION} />, {
    wrapper: providers(chat),
  });
  const divider = () =>
    screen
      .findByRole('separator', { name: /new messages|yeni mesajlar/i, hidden: true })
      .then((element) => element.closest('[data-seq]')?.getAttribute('data-seq'));
  expect(await divider()).toBe('26');
  // The route reuses the component when only its parameter changes.
  rerender(<ConversationTimeline conversationId={OTHER_CONVERSATION} />);
  await screen.findByText('message 60');
  expect(await divider()).toBe('51');
});

test('a link to a conversation the device does not know waits for the list to be synchronised', async () => {
  const chat = new FakeChat();
  chat.add(...messages(1, 5));
  let synced = (): void => undefined;
  chat.synced = new Promise((resolve) => {
    synced = resolve;
  });
  const NEW = '0193a2b4-0000-7000-8000-0000000000c4';
  render(<ConversationTimeline conversationId={NEW} />, { wrapper: providers(chat) });
  // The connection is up and the list holds conversations, but the first /sync still runs.
  await screen.findByRole('status', { hidden: true }).catch(() => undefined);
  expect(screen.queryByText(/no longer a member|artık üyesi değilsiniz/)).toBeNull();
  // The sync lists it (the user was just added): it opens.
  act(() => {
    chat.add(message(1, { conversationId: NEW, id: '0193a2b4-0000-7000-9000-2000000000001' }));
  });
  await screen.findByText('message 1');
  synced();
  // Another link, after the sync: not found at once.
  cleanup();
  render(<ConversationTimeline conversationId={OTHER_CONVERSATION} />, {
    wrapper: providers(chat),
  });
  await screen.findByText(/no longer a member|artık üyesi değilsiniz/);
});

test('a conversation the user no longer belongs to says so and takes no message', async () => {
  const chat = new FakeChat();
  chat.add(...messages(1, 5));
  const screenOf = (id: string) => (
    <>
      <ConversationHeader conversationId={id} />
      <ConversationTimeline conversationId={id} />
      <Composer conversationId={id} />
    </>
  );
  render(screenOf(CONVERSATION), { wrapper: providers(chat) });
  await screen.findByText('message 5');
  expect(screen.getByRole<HTMLTextAreaElement>('textbox').disabled).toBe(false);
  // Removed while it is open: the store drops it.
  act(() => {
    chat.drop(CONVERSATION);
  });
  await screen.findByText(/no longer a member|artık üyesi değilsiniz/);
  expect(screen.getByRole('heading', { name: /not found|bulunamadı/i })).toBeDefined();
  expect(screen.getByRole<HTMLTextAreaElement>('textbox').disabled).toBe(true);
});

test('thread replies are not rows of the main timeline', async () => {
  const chat = new FakeChat();
  const root = message(1);
  chat.add(root, message(2, { parentId: root.id, body: 'a reply' }), message(3));
  render(<ConversationTimeline conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  await screen.findByText('message 3');
  expect(screen.queryByText('a reply')).toBeNull();
});

test(
  'opening far behind: at the first unread message, in a bounded window, without paging there',
  async () => {
    const chat = new FakeChat();
    // 3,000 messages; the device holds the newest 500 (H = 2,500), the reader stopped at 100.
    const all = messages(1, 3000);
    chat.serverOnly = all.slice(0, 2500);
    chat.frontier = 2500n;
    chat.add(...all.slice(2500));
    chat.patch({ lastReadSeq: 100n, unread: 2900n });
    render(<ConversationTimeline conversationId={CONVERSATION} />, { wrapper: providers(chat) });
    const divider = await screen.findByRole(
      'separator',
      { name: /new messages|yeni mesajlar/i, hidden: true },
      LONG_WINDOW,
    );
    expect(divider.closest('[data-seq]')?.getAttribute('data-seq')).toBe('101');
    // Its surroundings were read (a detached range), not 48 pages from the newest one; the window
    // stays bounded (this list renders every row it holds: its viewport is tall).
    expect(chat.arounds.at(0)).toEqual([101n, 'around']);
    expect(chat.stored.filter((m) => m.seq < 2400n).length).toBeLessThan(500);
    expect(document.querySelectorAll('[data-seq]').length).toBeLessThanOrEqual(260);
    // Reading it moves the read cursor (this is not a jump).
    await waitFor(() => {
      expect(chat.reads.length).toBeGreaterThan(0);
    }, LONG_WINDOW);
    // Once the paging has reached the conversation's start (its first row drawn), the window is
    // still bounded: on a slow machine the checks above may run before it has paged far.
    await screen.findByText('message 1', {}, LONG_WINDOW);
    expect(chat.stored.filter((m) => m.seq < 2400n).length).toBeLessThan(500);
    expect(document.querySelectorAll('[data-seq]').length).toBeLessThanOrEqual(260);
  },
  LONG_WINDOW.timeout,
);

test(
  'a jump outside the held window: its surroundings, the cursor untouched, the way back',
  async () => {
    const chat = new FakeChat();
    const all = messages(1, 1000);
    chat.serverOnly = all.slice(0, 900);
    chat.frontier = 900n;
    chat.add(...all.slice(900));
    // The reader stopped below the rows the jump draws, so a row seen there would move the read
    // cursor: with the cursor at the newest message nothing seen could, and the check of the
    // untouched cursor below would hold whatever the window does during a jump.
    chat.patch({ lastReadSeq: 100n, unread: 900n });
    const leave = vi.fn();
    const { rerender } = render(
      <ConversationTimeline conversationId={CONVERSATION} targetSeq={300n} onLeaveTarget={leave} />,
      { wrapper: providers(chat) },
    );
    const target = await screen.findByText('message 300', {}, LONG_WINDOW);
    expect(target.closest('article')?.className).toContain('bg-selected');
    expect(chat.arounds.at(0)).toEqual([300n, 'around']);
    // Only the surroundings were read; the newest messages are not in the window.
    expect(screen.queryByText('message 1000')).toBeNull();
    // The read cursor did not move while the jump is shown. Checked once the paging to the
    // conversation's start is over (its first row drawn, the marker read), then after twice the
    // seen delay: on a slow machine a fixed wait right after the target is found ends while the
    // list still pages, before a seen report could have been made, and proves nothing.
    await screen.findByText('message 1', {}, LONG_WINDOW);
    await waitFor(() => {
      expect(
        screen
          .getByText(/^(Start of the conversation|Konuşmanın başı)$/)
          .getAttribute('aria-hidden'),
      ).toBe('false');
    }, LONG_WINDOW);
    await new Promise((resolve) => setTimeout(resolve, 300));
    expect(chat.reads).toEqual([]);

    await userEvent.click(
      screen.getByText(/^(Back to the newest messages|En yeni mesajlara dön)$/),
    );
    expect(leave).toHaveBeenCalledTimes(1);
    rerender(<ConversationTimeline conversationId={CONVERSATION} onLeaveTarget={leave} />);
    await screen.findByText('message 1000', {}, LONG_WINDOW);
    expect(screen.queryByText('message 300')).toBeNull();
    expect(screen.queryByText(/^(Back to the newest messages|En yeni mesajlara dön)$/)).toBeNull();
  },
  LONG_WINDOW.timeout,
);

test('a jump to a thread reply shows its root unmarked; a jump to a message marks it (P20 (gy) 5)', async () => {
  const chat = new FakeChat();
  const root = message(5);
  chat.add(
    ...messages(1, 4),
    root,
    message(6, { parentId: root.id, body: 'the reply' }),
    ...messages(7, 9),
  );
  const { rerender } = render(
    <ConversationTimeline conversationId={CONVERSATION} targetSeq={6n} />,
    {
      wrapper: providers(chat),
    },
  );
  await screen.findByText(/^(The message you opened is shown|Aranan mesaj gösteriliyor)/);
  // The root stands for the reply in the main timeline: centred, not marked; the thread panel
  // marks the reply.
  expect(await screen.findByText('message 5')).toBeDefined();
  expect(screen.queryByRole('article', { current: true })).toBeNull();
  expect(screen.queryByRole('article', { name: /aranan mesaj|the message you opened/ })).toBeNull();

  rerender(<ConversationTimeline conversationId={CONVERSATION} targetSeq={8n} />);
  const hit = await screen.findByRole('article', { name: /aranan mesaj|the message you opened/ });
  expect(hit.textContent).toContain('message 8');
  expect(screen.getAllByRole('article', { current: true })).toHaveLength(1);
});

test('a jump that cannot be loaded names the connection; a retry gets there', async () => {
  const chat = new FakeChat();
  const all = messages(1, 60);
  chat.serverOnly = all.slice(0, 5);
  chat.frontier = 5n;
  chat.add(...all.slice(5));
  chat.loadOlderFails = true;
  render(<ConversationTimeline conversationId={CONVERSATION} targetSeq={2n} />, {
    wrapper: providers(chat),
  });
  await screen.findByText(/no connection|bağlantı yok/i);
  chat.loadOlderFails = false;
  // The banner's retry (the history header above the rows offers one too).
  const [retry] = screen.getAllByRole('button', {
    name: /^(Try again|Yeniden dene)$/,
    hidden: true,
  });
  if (retry === undefined) throw new Error('no retry');
  await userEvent.click(retry);
  const reached = await screen.findByText('message 2');
  await waitFor(() => {
    expect(reached.closest('article')?.className).toContain('bg-selected');
  });

  // A seq no visible message has: not found, the newest messages shown.
  cleanup();
  const gone = new FakeChat();
  gone.add(...messages(1, 10), ...messages(12, 20));
  render(<ConversationTimeline conversationId={CONVERSATION} targetSeq={11n} />, {
    wrapper: providers(gone),
  });
  await screen.findByText(/not found or was deleted|bulunamadı ya da silindi/i);
  await screen.findByText('message 20');
});

test('the start-of-conversation marker is read only while the first row is drawn (P20 (gj))', async () => {
  // Every row drawn (the tall viewport of `providers`): the marker is read before the first one.
  const chat = new FakeChat();
  chat.add(...messages(1, 40));
  render(<ConversationTimeline conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  const marker = await screen.findByText(/^(Start of the conversation|Konuşmanın başı)$/);
  await waitFor(() => {
    expect(marker.getAttribute('aria-hidden')).toBe('false');
  });
  expect(screen.getAllByRole('article', { hidden: true }).at(0)?.getAttribute('aria-setsize')).toBe(
    '-1',
  );

  // Only the newest rows drawn: the marker stays in the DOM, hidden from the accessibility tree.
  cleanup();
  const Providers = providers(chat);
  render(
    <Providers>
      <VirtuosoMockContext value={{ viewportHeight: 400, itemHeight: 40 }}>
        <ConversationTimeline conversationId={CONVERSATION} />
      </VirtuosoMockContext>
    </Providers>,
  );
  await screen.findByText('message 40');
  expect(screen.queryByText('message 1')).toBeNull();
  const away = screen.getByText(/^(Start of the conversation|Konuşmanın başı)$/);
  expect(away.getAttribute('aria-hidden')).toBe('true');
});

test(
  'a window that does not reach the newest message says that new messages came (P20 (gm))',
  async () => {
    const chat = new FakeChat();
    const all = messages(1, 1000);
    chat.serverOnly = all.slice(0, 900);
    chat.frontier = 900n;
    chat.add(...all.slice(900));
    chat.patch({ lastReadSeq: 1000n, unread: 0n });
    render(<ConversationTimeline conversationId={CONVERSATION} targetSeq={300n} />, {
      wrapper: providers(chat),
    });
    await screen.findByText('message 300', {}, LONG_WINDOW);
    const button = (name: RegExp) =>
      screen.findByRole('button', { name, hidden: true }, LONG_WINDOW);
    await button(/^(Go to the newest messages|En yeni mesajlara git)$/);

    // A message of another arrives at the newest messages, outside the window.
    act(() => {
      chat.add(message(1001));
      chat.patch({ unread: 1n });
    });
    await button(/^(New messages|Yeni mesajlar var)$/);
    // A row read after it lowers the count again: the new message is still not seen.
    act(() => {
      chat.patch({ unread: 0n });
    });
    const latest = await button(/^(New messages|Yeni mesajlar var)$/);
    expect(screen.queryByText('message 1001')).toBeNull();
    await userEvent.click(latest);
    await screen.findByText('message 1001', {}, LONG_WINDOW);
  },
  LONG_WINDOW.timeout,
);

test('messages stored before the window learns that it no longer reaches the newest one count as new', async () => {
  // The reader is scrolled up in a window that reaches the newest message (a jump's target near
  // the start); the engine then skips a gap: the unread count grows at once, the window learns
  // only on its next read that it no longer reaches the newest message.
  const chat = new FakeChat();
  chat.add(...messages(1, 40));
  chat.patch({ lastReadSeq: 40n, unread: 0n });
  const Providers = providers(chat);
  render(
    <Providers>
      <VirtuosoMockContext value={{ viewportHeight: 400, itemHeight: 40 }}>
        <ConversationTimeline conversationId={CONVERSATION} targetSeq={5n} />
      </VirtuosoMockContext>
    </Providers>,
  );
  await screen.findByText('message 5');
  const button = (name: RegExp) => screen.findByRole('button', { name, hidden: true });
  // jsdom does not scroll: the scroller says where it is, and the list hears it leave the end.
  const scroller = document.querySelector<HTMLElement>('[data-virtuoso-scroller]');
  if (scroller === null) throw new Error('no scroller');
  Object.defineProperty(scroller, 'scrollHeight', { configurable: true, value: 1600 });
  Object.defineProperty(scroller, 'offsetHeight', { configurable: true, value: 400 });
  const scrollTo = (top: number) => {
    act(() => {
      scroller.scrollTop = top;
      scroller.dispatchEvent(new Event('scroll'));
    });
  };
  scrollTo(1200);
  scrollTo(0);
  await button(/^(Go to the newest messages|En yeni mesajlara git)$/);
  act(() => {
    chat.frontier = 1000n;
    chat.add(...messages(1001, 1050));
    chat.patch({ unread: 50n });
  });
  await button(/^(New messages|Yeni mesajlar var)$/);
  expect(screen.queryByText('message 1050')).toBeNull();
});
