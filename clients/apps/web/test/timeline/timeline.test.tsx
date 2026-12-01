// The timeline against a hand-driven client: where it opens, what it reports as seen, what a new
// message re-renders, the row states and the jump to a `seq`.
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { parseBody } from '../../src/features/timeline/format/parse.ts';
import type * as ParseModule from '../../src/features/timeline/format/parse.ts';
import { ConversationTimeline, TypingIndicator } from '../../src/features/timeline/index.ts';
import { CONVERSATION, FakeChat, message, OTHER, pendingSend, providers, SELF } from './chat.tsx';

vi.mock('../../src/features/timeline/format/parse.ts', async (original) => {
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

test('a jump shows the target in its surroundings and returns to the newest', async () => {
  const chat = new FakeChat();
  chat.add(...messages(1, 60));
  const leave = vi.fn();
  render(
    <ConversationTimeline conversationId={CONVERSATION} targetSeq={12n} onLeaveTarget={leave} />,
    { wrapper: providers(chat) },
  );
  const target = await screen.findByText('message 12');
  expect(target.closest('article')?.className).toContain('bg-selected');
  await userEvent.click(screen.getByText(/^(Back to the newest messages|En yeni mesajlara dön)$/));
  expect(leave).toHaveBeenCalledTimes(1);

  // Older than what can be loaded: the newest messages, with the reason.
  cleanup();
  const later = new FakeChat();
  later.add(...messages(6, 60));
  render(<ConversationTimeline conversationId={CONVERSATION} targetSeq={2n} />, {
    wrapper: providers(later),
  });
  await screen.findByText(/cannot be shown in this version|bu sürümde gösterilemiyor/i);
});
