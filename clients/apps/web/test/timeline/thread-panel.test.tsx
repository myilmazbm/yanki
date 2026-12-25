// The thread panel against a hand-driven client ("Thread (T1)"): it reads the thread's page when
// the device cannot show the thread as its summary says, once per state of the summary; it never
// marks anything read; a root below the user's visibility is a placeholder; the replies it drew
// count as seen, and the root's button says when one passed unseen (P20 (hc)).
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import { createFormatters } from '@yanki/i18n';
import { afterEach, beforeAll, beforeEach, expect, test, vi } from 'vitest';
import type { TimelineEntry } from '../../src/data/index.ts';
import { Composer } from '../../src/features/composer/index.ts';
import ThreadPanel from '../../src/features/threads/ThreadPanel.tsx';
import { ThreadSummary } from '../../src/features/threads/ThreadSummary.tsx';
import { MessageList } from '../../src/features/timeline/MessageList.tsx';
import { CONVERSATION, FakeChat, message, pendingSend, providers, loadParts } from './chat.tsx';

// The lazy parts are loaded before any test renders one.
beforeAll(loadParts);

beforeEach(() => {
  vi.spyOn(document, 'hasFocus').mockReturnValue(true);
});
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const ROOT = message(5);

function panel(chat: FakeChat) {
  render(
    <ThreadPanel
      conversationId={CONVERSATION}
      rootId={ROOT.id}
      onClose={() => undefined}
      renderList={(entries: readonly TimelineEntry[], label: string) => (
        <MessageList entries={entries} label={label} />
      )}
      composer={<Composer conversationId={CONVERSATION} parentId={ROOT.id} />}
    />,
    { wrapper: providers(chat) },
  );
}

test('fewer replies held than counted: the newest page once; nothing is marked read', async () => {
  const chat = new FakeChat();
  chat.add(ROOT, message(6, { parentId: ROOT.id }));
  chat.viewPatches.set(ROOT.id, { thread: { replyCount: 3, lastReplySeq: 9n } });
  chat.threadPage = {
    hasMore: false,
    rootVisible: true,
    replies: [message(8, { parentId: ROOT.id }), message(9, { parentId: ROOT.id })],
  };
  panel(chat);
  await screen.findByText('message 9');
  expect(screen.getByText('message 5')).toBeDefined();
  expect(screen.getByText('message 6')).toBeDefined();
  expect(chat.threadReads).toEqual([[ROOT.id, undefined]]);

  // Another change that leaves the summary as it was reads nothing more.
  act(() => {
    chat.patch({ messagesVersion: 50 });
  });
  await new Promise((resolve) => setTimeout(resolve, 20));
  expect(chat.threadReads).toHaveLength(1);

  // A stale summary (replies the device may have missed) reads the page again, once.
  chat.threadPage = { hasMore: false, rootVisible: true, replies: [] };
  chat.viewPatches.set(ROOT.id, {
    thread: { replyCount: 3, lastReplySeq: 9n },
    threadStale: true,
  });
  act(() => {
    chat.patch({ messagesVersion: 51 });
  });
  await waitFor(() => {
    expect(chat.threadReads).toHaveLength(2);
  });
  act(() => {
    chat.patch({ messagesVersion: 52 });
  });
  await new Promise((resolve) => setTimeout(resolve, 20));
  expect(chat.threadReads).toHaveLength(2);
  // The panel never moves the read cursor.
  expect(chat.reads).toEqual([]);
});

test('no level known yet (a first load): no read and no failure, one read at 3', async () => {
  const chat = new FakeChat();
  chat.publish({ featureLevel: 0, featureLevelKnown: false });
  chat.viewPatches.set(ROOT.id, { thread: { replyCount: 1, lastReplySeq: 6n } });
  chat.threadPage = {
    hasMore: false,
    rootVisible: true,
    replies: [ROOT, message(6, { parentId: ROOT.id })],
  };
  panel(chat);
  await new Promise((resolve) => setTimeout(resolve, 20));
  expect(chat.threadReads).toEqual([]);
  expect(screen.queryByText(/could not|okunamadı/i)).toBeNull();

  act(() => {
    chat.publish({ featureLevel: 3, featureLevelKnown: true });
  });
  await screen.findByText('message 6');
  expect(chat.threadReads).toEqual([[ROOT.id, undefined]]);
});

test('a held root without a summary: the page once, even when it leaves the summary stale', async () => {
  const chat = new FakeChat();
  chat.add(ROOT);
  chat.threadPage = {
    hasMore: false,
    rootVisible: true,
    replies: [message(6, { parentId: ROOT.id }), message(7, { parentId: ROOT.id })],
  };
  // The root sits below the history frontier (a jump): the summary the page leaves is the base
  // alone, marked stale. The page just read is that state; it is not read a second time.
  const read = chat.client.loadThread.bind(chat.client);
  Object.assign(chat.client, {
    loadThread: (...args: Parameters<typeof read>) => {
      chat.viewPatches.set(ROOT.id, {
        thread: { replyCount: 2, lastReplySeq: 7n },
        threadStale: true,
      });
      return read(...args);
    },
  });
  panel(chat);
  await screen.findByText('message 7');
  await new Promise((resolve) => setTimeout(resolve, 20));
  expect(chat.threadReads).toEqual([[ROOT.id, undefined]]);
  // A later change of the summary still reads again.
  chat.viewPatches.set(ROOT.id, { thread: { replyCount: 3, lastReplySeq: 9n }, threadStale: true });
  act(() => {
    chat.patch({ messagesVersion: 60 });
  });
  await waitFor(() => {
    expect(chat.threadReads).toHaveLength(2);
  });
});

test('a read that failed while offline is made again when the connection opens', async () => {
  const chat = new FakeChat();
  chat.publish({ connection: 'reconnecting' });
  chat.viewPatches.set(ROOT.id, { thread: { replyCount: 1, lastReplySeq: 6n } });
  chat.add(ROOT);
  chat.threadPage = {
    hasMore: false,
    rootVisible: true,
    replies: [message(6, { parentId: ROOT.id })],
  };
  const read = chat.client.loadThread.bind(chat.client);
  let offline = true;
  Object.assign(chat.client, {
    loadThread: (...args: Parameters<typeof read>) => {
      if (!offline) return read(...args);
      chat.threadReads.push([ROOT.id, undefined]);
      return Promise.reject(new TypeError('Failed to fetch'));
    },
  });
  panel(chat);
  await screen.findByText(/could not be read|okunamadı/i);
  offline = false;
  act(() => {
    chat.publish({ connection: 'open' });
  });
  await screen.findByText('message 6');
  expect(chat.threadReads).toHaveLength(2);
});

test('a failed reply the user discards leaves the panel at once', async () => {
  const chat = new FakeChat();
  chat.add(ROOT);
  chat.patch({ outbox: [pendingSend('failed-reply', { parentId: ROOT.id, state: 'failed' })] });
  panel(chat);
  await screen.findByText('on its way');

  act(() => {
    chat.patch({ outbox: [] });
  });
  await waitFor(() => {
    expect(screen.queryByText('on its way')).toBeNull();
  });
});

test('a root below the user visibility: a placeholder above the replies it can see', async () => {
  const chat = new FakeChat();
  chat.threadPage = {
    hasMore: false,
    rootVisible: false,
    replies: [message(7, { parentId: ROOT.id })],
  };
  panel(chat);
  await screen.findByText('message 7');
  expect(screen.getByText(/before you joined|katılmadan önceye/)).toBeDefined();
  expect(chat.threadReads).toEqual([[ROOT.id, undefined]]);
  expect(chat.reads).toEqual([]);
});

test('a reply a jump asked for is read from an older page, marked and given the focus (P20 (gb))', async () => {
  // jsdom draws nothing to scroll.
  Element.prototype.scrollIntoView = () => undefined;
  const chat = new FakeChat();
  const replies = Array.from({ length: 60 }, (_, index) =>
    message(6 + index, { parentId: ROOT.id }),
  );
  chat.add(ROOT, ...replies);
  chat.viewPatches.set(ROOT.id, { thread: { replyCount: 60, lastReplySeq: 65n } });
  render(
    <ThreadPanel
      conversationId={CONVERSATION}
      rootId={ROOT.id}
      targetSeq={7n}
      onClose={() => undefined}
      renderList={(entries, label, target) => (
        <MessageList entries={entries} label={label} target={target} />
      )}
      composer={<Composer conversationId={CONVERSATION} parentId={ROOT.id} />}
    />,
    { wrapper: providers(chat) },
  );
  // Not on the newest page of 50: the panel widens its window until the reply is held.
  const hit = await screen.findByRole('article', { name: /aranan mesaj/ });
  expect(hit.getAttribute('aria-current')).toBe('true');
  expect(hit.getAttribute('aria-describedby')).toBeTruthy();
  expect(
    document.getElementById(hit.getAttribute('aria-describedby') ?? '')?.textContent,
  ).toContain('message 7');
  expect(screen.getAllByRole('article', { current: true })).toHaveLength(1);
  await waitFor(() => {
    expect(document.activeElement).toBe(hit);
  });
  expect(hit.tabIndex).toBe(0);
});

test('the replies the panel drew are noted as seen, the root is not (P20 (hc))', async () => {
  const chat = new FakeChat();
  const reply = message(6, { parentId: ROOT.id });
  chat.add(ROOT, reply);
  chat.viewPatches.set(ROOT.id, { thread: { replyCount: 1, lastReplySeq: 6n } });
  panel(chat);
  await screen.findByText('message 6');
  await waitFor(() => {
    expect(chat.seenNotes).toContain(reply.id);
  });
  expect(chat.seenNotes).not.toContain(ROOT.id);
});

test("the root's reply button says a reply passed unseen mentions the user (P20 (hc))", () => {
  const chat = new FakeChat();
  chat.add(ROOT);
  const view = { ...chat.viewOf(ROOT), thread: { replyCount: 1, lastReplySeq: 6n } };
  render(
    <ThreadSummary
      conversationId={CONVERSATION}
      view={view}
      tabIndex={0}
      onOpen={() => undefined}
    />,
    {
      wrapper: providers(chat),
    },
  );
  expect(screen.getByRole('button').textContent).not.toContain('bahsediliyor');
  act(() => {
    chat.publish({ unseenThreads: new Map([[ROOT.id, 'mention']]) });
  });
  expect(screen.getByRole('button', { name: /yanıtlarda sizden bahsediliyor/ })).toBeDefined();
  act(() => {
    chat.publish({ unseenThreads: new Map() });
  });
  expect(screen.getByRole('button').textContent).not.toContain('bahsediliyor');
});

test("the root's button names the day of a last reply that is not from today", () => {
  const chat = new FakeChat();
  chat.add(ROOT);
  const format = createFormatters('tr');
  const line = (lastReplyAt: number): string => {
    cleanup();
    const view = {
      ...chat.viewOf(ROOT),
      thread: { replyCount: 1, lastReplySeq: 6n, lastReplyAt },
    };
    render(
      <ThreadSummary
        conversationId={CONVERSATION}
        view={view}
        tabIndex={0}
        onOpen={() => undefined}
      />,
      { wrapper: providers(chat) },
    );
    return screen.getByRole('button').textContent;
  };
  const today = new Date().setHours(0, 0, 0, 0);
  expect(line(today)).toContain(`son yanıt ${format.time(today)}`);
  expect(line(today - 1)).toContain(`son yanıt ${format.dateTime(today - 1)}`);
});
