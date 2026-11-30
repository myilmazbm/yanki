import { act, render, renderHook, waitFor } from '@testing-library/react';
import { memo } from 'react';
import type { ReactNode } from 'react';
import { describe, expect, test } from 'vitest';
import {
  ChatClientProvider,
  TIMELINE_BASE_INDEX,
  useConversation,
  useConversationFocus,
  useConversationIds,
  useTimeline,
} from '../src/index.js';
import { conversationView, FakeChat, message, outboxEntry, SELF } from './fake-client.js';

function wrapper(chat: FakeChat) {
  return function Wrapper({ children }: { children: ReactNode }) {
    return <ChatClientProvider client={chat.client}>{children}</ChatClientProvider>;
  };
}

describe('conversation list', () => {
  test('a new message re-renders the list and its own row, not every row', () => {
    const chat = new FakeChat();
    for (const [index, id] of ['a', 'b', 'c'].entries()) {
      chat.put(conversationView(id, { lastMessageAt: 10 - index }));
    }
    const rowRenders = new Map<string, number>();
    const shown = new Map<string, string>();
    let order: readonly string[] = [];
    // The app's rows are memoized by the React Compiler; `memo` stands in for it here.
    const Row = memo(function Row({ id }: { id: string }) {
      const view = useConversation(id);
      rowRenders.set(id, (rowRenders.get(id) ?? 0) + 1);
      shown.set(id, String(view?.unread ?? 0n));
      return <li>{`${id}:${String(view?.unread ?? 0n)}`}</li>;
    });
    function List() {
      const ids = useConversationIds();
      order = ids;
      return (
        <ul>
          {ids.map((id) => (
            <Row key={id} id={id} />
          ))}
        </ul>
      );
    }
    render(<List />, { wrapper: wrapper(chat) });
    expect(order).toEqual(['a', 'b', 'c']);

    // A message in `c` moves it to the top: the list re-orders, only `c`'s row renders again.
    act(() => {
      chat.patch('c', { lastMessageAt: 20, lastSeq: 1n, unread: 1n, messagesVersion: 1 });
    });
    expect(order).toEqual(['c', 'a', 'b']);
    expect(shown.get('c')).toBe('1');
    expect(Object.fromEntries(rowRenders)).toEqual({ a: 1, b: 1, c: 2 });

    // Another message in `c` (same order): the list does not change, `c`'s row renders.
    act(() => {
      chat.patch('c', { lastMessageAt: 21, lastSeq: 2n, unread: 2n, messagesVersion: 2 });
    });
    expect(Object.fromEntries(rowRenders)).toEqual({ a: 1, b: 1, c: 3 });
  });
});

describe('timeline window', () => {
  const C = 'conv';

  function setUp(stored: number, onServer: number) {
    const chat = new FakeChat();
    chat.put(conversationView(C, { lastSeq: BigInt(stored + onServer) }));
    const all = Array.from({ length: stored + onServer }, (_, i) => message(C, i + 1));
    chat.server.set(C, all.slice(0, onServer));
    chat.stored.set(C, all.slice(onServer));
    return chat;
  }

  test('prepending older pages lowers firstItemIndex by exactly what was prepended', async () => {
    const chat = setUp(60, 70);
    const { result } = renderHook(() => useTimeline(C, { pageSize: 50 }), {
      wrapper: wrapper(chat),
    });
    await waitFor(() => {
      expect(result.current.loaded).toBe(true);
    });
    expect(result.current.entries).toHaveLength(50);
    expect(result.current.firstItemIndex).toBe(TIMELINE_BASE_INDEX);
    const shown = result.current.entries[0];

    // The rest of the device's messages (10) is less than a page: the server's page is fetched
    // and the device then reads a whole page below the window (40 of the server's).
    act(() => {
      result.current.loadOlder();
    });
    await waitFor(() => {
      expect(result.current.loadingOlder).toBe(false);
    });
    expect(result.current.entries).toHaveLength(100);
    expect(result.current.firstItemIndex).toBe(TIMELINE_BASE_INDEX - 50);
    // The row shown before keeps its absolute index and its entry object.
    expect(result.current.entries[50]).toBe(shown);
    expect(result.current.hasOlder).toBe(true);

    act(() => {
      result.current.loadOlder();
    });
    await waitFor(() => {
      expect(result.current.hasOlder).toBe(false);
    });
    expect(result.current.entries).toHaveLength(130);
    expect(result.current.firstItemIndex).toBe(TIMELINE_BASE_INDEX - 80);
    expect(result.current.entries.map((e) => (e.kind === 'message' ? e.message.seq : 0n))).toEqual(
      Array.from({ length: 130 }, (_, i) => BigInt(i + 1)),
    );
  });

  test('a pending send turns into its stored message in place; untouched rows keep their objects', async () => {
    const chat = setUp(3, 0);
    const { result } = renderHook(() => useTimeline(C), { wrapper: wrapper(chat) });
    await waitFor(() => {
      expect(result.current.loaded).toBe(true);
    });
    const before = result.current.entries;

    act(() => {
      chat.patch(C, { outbox: [outboxEntry(C, 'mine', 1)] });
    });
    // Shown at once, before any read.
    expect(result.current.entries.map((e) => e.key)).toEqual(['m:m-1', 'm:m-2', 'm:m-3', 'c:mine']);

    // The Ack: the message is stored, the outbox entry leaves; the row keeps its key.
    const stored = { ...message(C, 4, SELF), clientMsgId: 'mine' };
    chat.stored.get(C)?.push(stored);
    act(() => {
      chat.patch(C, { outbox: [], messagesVersion: 1, lastSeq: 4n });
    });
    // No frame without the row: the leaving entry stays until the read shows the message.
    expect(result.current.entries.at(-1)?.key).toBe('c:mine');
    await waitFor(() => {
      expect(result.current.entries.at(-1)?.kind).toBe('message');
    });
    expect(result.current.entries.map((e) => e.key)).toEqual(['m:m-1', 'm:m-2', 'm:m-3', 'c:mine']);
    expect(result.current.entries.slice(0, 3)).toEqual(before);
    for (let i = 0; i < 3; i++) expect(result.current.entries[i]).toBe(before[i]);
  });

  test('what was seen moves the read cursor only while the timeline is readable', async () => {
    const chat = setUp(5, 0);
    const { result, rerender } = renderHook(
      ({ readable }: { readable: boolean }) => useTimeline(C, { readable }),
      { wrapper: wrapper(chat), initialProps: { readable: false } },
    );
    await waitFor(() => {
      expect(result.current.loaded).toBe(true);
    });
    act(() => {
      result.current.markSeen(3n);
      result.current.markSeen(5n);
      result.current.markSeen(4n);
    });
    expect(chat.reads).toEqual([]);
    rerender({ readable: true });
    expect(chat.reads).toEqual([[C, 5n]]);
    // At or below the cursor: nothing more is sent.
    chat.patch(C, { lastReadSeq: 5n });
    act(() => {
      result.current.markSeen(5n);
    });
    expect(chat.reads).toEqual([[C, 5n]]);
  });
});

describe('focus', () => {
  test('only conversations the store knows are sent; a refused set is sent again on the next change', async () => {
    const chat = new FakeChat();
    chat.put(conversationView('a'));
    const flushed = () => act(() => Promise.resolve());
    const known = renderHook(
      () => {
        useConversationFocus('a');
      },
      { wrapper: wrapper(chat) },
    );
    // A stale route: the store does not know `gone`, which would make the server refuse all.
    const stale = renderHook(
      () => {
        useConversationFocus('gone');
      },
      { wrapper: wrapper(chat) },
    );
    await flushed();
    expect(chat.focused).toEqual([['a']]);

    // The conversation arrives (a sync): it joins the set.
    act(() => {
      chat.put(conversationView('gone'));
    });
    expect(chat.focused.at(-1)).toEqual(['gone', 'a']);

    // Refused: the set is unknown on the server, so the next change sends again, even one that
    // asks for what was refused.
    chat.focusFails = true;
    stale.unmount();
    await flushed();
    expect(chat.focused.at(-1)).toEqual(['a']);
    chat.focusFails = false;
    const again = renderHook(
      () => {
        useConversationFocus('a');
      },
      { wrapper: wrapper(chat) },
    );
    await flushed();
    expect(chat.focused.at(-1)).toEqual(['a']);
    expect(chat.focused).toHaveLength(4);
    again.unmount();
    known.unmount();
  });
});
