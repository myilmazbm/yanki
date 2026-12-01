// The thread panel against a hand-driven client ("Thread (T1)"): it reads the thread's page when
// the device cannot show the thread as its summary says, once per state of the summary; it never
// marks anything read; a root below the user's visibility is a placeholder.
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import type { TimelineEntry } from '../../src/data/index.ts';
import { Composer } from '../../src/features/composer/index.ts';
import ThreadPanel from '../../src/features/threads/ThreadPanel.tsx';
import { MessageList } from '../../src/features/timeline/MessageList.tsx';
import { CONVERSATION, FakeChat, message, pendingSend, providers } from './chat.tsx';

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

test('a reload before the first Welcome: no read and no failure below level 3, one read at 3', async () => {
  const chat = new FakeChat();
  chat.publish({ featureLevel: 0 });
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
    chat.publish({ featureLevel: 3 });
  });
  await screen.findByText('message 6');
  expect(chat.threadReads).toEqual([[ROOT.id, undefined]]);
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
