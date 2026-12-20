import { act, render, renderHook, waitFor } from '@testing-library/react';
import { memo } from 'react';
import type { ReactNode } from 'react';
import { describe, expect, test } from 'vitest';
import {
  ChatClientProvider,
  countsAsUnread,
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

    // The rest of the device's messages (10) comes first, then the server's pages.
    const load = async () => {
      act(() => {
        result.current.loadOlder();
      });
      await waitFor(() => {
        expect(result.current.loadingOlder).toBe(false);
      });
    };
    await load();
    expect(result.current.entries).toHaveLength(60);
    expect(result.current.firstItemIndex).toBe(TIMELINE_BASE_INDEX - 10);
    // The row shown before keeps its absolute index and its entry object.
    expect(result.current.entries[10]).toBe(shown);
    expect(result.current.hasOlder).toBe(true);

    await load();
    await load();
    expect(result.current.hasOlder).toBe(false);
    expect(result.current.entries).toHaveLength(130);
    expect(result.current.firstItemIndex).toBe(TIMELINE_BASE_INDEX - 80);
    expect(result.current.entries.map((e) => (e.kind === 'message' ? e.message.seq : 0n))).toEqual(
      Array.from({ length: 130 }, (_, i) => BigInt(i + 1)),
    );
  });

  test('the window stays bounded: going up drops the newest rows, going down drops the oldest', async () => {
    const chat = setUp(400, 0);
    const { result } = renderHook(() => useTimeline(C, { pageSize: 50, maxEntries: 100 }), {
      wrapper: wrapper(chat),
    });
    await waitFor(() => {
      expect(result.current.loaded).toBe(true);
    });
    const seqs = () =>
      result.current.entries.map((e) => (e.kind === 'message' ? Number(e.message.seq) : 0));
    const settle = async () => {
      await waitFor(() => {
        expect(result.current.loadingOlder || result.current.loadingNewer).toBe(false);
      });
    };
    // The reader is at the top rows of the window while it grows upwards.
    for (let page = 0; page < 4; page += 1) {
      act(() => {
        result.current.setVisibleRange(
          result.current.firstItemIndex,
          result.current.firstItemIndex + 10,
        );
        result.current.loadOlder();
      });
      await settle();
    }
    // At most `maxEntries`, or the rows on screen with a page around them.
    expect(result.current.entries.length).toBeLessThanOrEqual(161);
    expect(seqs().at(0)).toBe(151);
    expect(result.current.hasNewer).toBe(true);
    // Back down: the newest rows come again, the oldest go; absolute indices stay consistent.
    const top = result.current.entries.at(-1);
    const topIndex = result.current.firstItemIndex + result.current.entries.length - 1;
    act(() => {
      const end = result.current.firstItemIndex + result.current.entries.length - 1;
      result.current.setVisibleRange(end - 10, end);
      result.current.loadNewer();
    });
    await settle();
    // At most `maxEntries`, or the rows on screen with a page around them.
    expect(result.current.entries.length).toBeLessThanOrEqual(161);
    expect(result.current.entries[topIndex - result.current.firstItemIndex]).toBe(top);
    while (result.current.hasNewer) {
      act(() => {
        const end = result.current.firstItemIndex + result.current.entries.length - 1;
        result.current.setVisibleRange(end - 10, end);
        result.current.loadNewer();
      });
      await settle();
    }
    expect(seqs().at(-1)).toBe(400);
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

  test('a message stored below the lowest row after it was read joins the window (flow B9)', async () => {
    // A new conversation: the own send's Ack (seq 2) is stored before the other writer's seq 1.
    const chat = setUp(0, 0);
    const { result } = renderHook(() => useTimeline(C), { wrapper: wrapper(chat) });
    await waitFor(() => {
      expect(result.current.loaded).toBe(true);
    });
    act(() => {
      chat.patch(C, { outbox: [outboxEntry(C, 'mine', 1)] });
    });
    chat.stored.set(C, [{ ...message(C, 2, SELF), clientMsgId: 'mine' }]);
    act(() => {
      chat.patch(C, { outbox: [], messagesVersion: 1, lastSeq: 2n });
    });
    await waitFor(() => {
      expect(result.current.entries.map((e) => e.key)).toEqual(['c:mine']);
    });
    expect(result.current.entries[0]?.kind).toBe('message');
    const firstIndex = result.current.firstItemIndex;

    chat.stored.get(C)?.unshift(message(C, 1));
    act(() => {
      chat.patch(C, { messagesVersion: 2 });
    });
    await waitFor(() => {
      expect(result.current.entries.map((e) => e.key)).toEqual(['m:m-1', 'c:mine']);
    });
    // Prepended: the row shown before keeps its absolute index.
    expect(result.current.firstItemIndex).toBe(firstIndex - 1);
  });

  test('a message stored while the window is first placed is shown (flow B9)', async () => {
    const chat = setUp(0, 0);
    // The Ack or event lands after the placement read the device and before it stood.
    const read = chat.client.messageViews.bind(chat.client);
    let first = true;
    chat.client.messageViews = async (id, query) => {
      const views = await read(id, query);
      if (first) {
        first = false;
        chat.stored.set(C, [message(C, 1)]);
        chat.patch(C, { messagesVersion: 1, lastSeq: 1n });
      }
      return views;
    };
    const { result } = renderHook(() => useTimeline(C), { wrapper: wrapper(chat) });
    await waitFor(() => {
      expect(result.current.entries.map((e) => e.key)).toEqual(['m:m-1']);
    });
  });

  test('an open at the first unread message takes in a message stored while it is placed', async () => {
    // m5-timeline-open-race: the conversation opens at its first unread message (seq 4) while
    // the newest one (seq 11) is stored, after the placement read the device and before it stood.
    const chat = setUp(10, 0);
    chat.patch(C, { lastReadSeq: 3n, unread: 7n });
    const read = chat.client.messageViews.bind(chat.client);
    let reads = 0;
    chat.client.messageViews = async (id, query) => {
      const views = await read(id, query);
      reads += 1;
      if (reads === 2) {
        chat.stored.get(C)?.push(message(C, 11));
        chat.patch(C, { messagesVersion: 1, lastSeq: 11n, unread: 8n });
      }
      return views;
    };
    const { result } = renderHook(() => useTimeline(C, { start: { at: 'unread', after: 3n } }), {
      wrapper: wrapper(chat),
    });
    await waitFor(() => {
      expect(result.current.entries.at(-1)?.key).toBe('m:m-11');
    });
    // Where it landed does not change, and the window knows it reaches the newest message.
    expect(result.current.placement.key).toBe('m:m-4');
    expect(result.current.hasNewer).toBe(false);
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

  test('a jump moves neither the read cursor nor the window of the newest messages', async () => {
    const chat = setUp(300, 0);
    const { result } = renderHook(() => useTimeline(C, { start: { at: 'seq', seq: 40n } }), {
      wrapper: wrapper(chat),
    });
    await waitFor(() => {
      expect(result.current.jump?.state).toBe('shown');
    });
    expect(result.current.hasNewer).toBe(true);
    expect(result.current.placement.key).toBe('m:m-40');
    act(() => {
      result.current.markSeen(60n);
    });
    expect(chat.reads).toEqual([]);
    act(() => {
      result.current.showLatest();
    });
    await waitFor(() => {
      expect(result.current.hasNewer).toBe(false);
    });
    expect(result.current.jump).toBeUndefined();
    act(() => {
      result.current.markSeen(300n);
    });
    expect(chat.reads).toEqual([[C, 300n]]);
  });

  test('a jump to a reply whose old root the device does not hold shows the root', async () => {
    // The device holds 251..300 (the frontier is 250); the root, seq 10, is only on the server.
    const chat = setUp(50, 250);
    chat.frontier.set(C, 250n);
    const reply = { ...message(C, 280), parentId: 'm-10' };
    const stored = chat.stored.get(C) ?? [];
    stored[stored.findIndex((m) => m.seq === 280n)] = reply;
    const { result } = renderHook(() => useTimeline(C, { start: { at: 'seq', seq: 280n } }), {
      wrapper: wrapper(chat),
    });
    await waitFor(() => {
      expect(result.current.jump?.state).toBe('shown');
    });
    expect(result.current.jump?.key).toBe('m:m-10');
    expect(result.current.hasNewer).toBe(true);
    expect(chat.reads).toEqual([]);
  });

  test('an open window whose rows the engine left below a skipped gap goes to the newest messages', async () => {
    // P20 (gm): the window holds 11..60; while it is open the engine skips a gap of more than
    // its threshold (a long sleep): the latest page 1001..1050 is stored and the history
    // frontier rises to 1000, so the window's rows are in no held range any more.
    const chat = setUp(60, 0);
    const { result } = renderHook(() => useTimeline(C, { pageSize: 50 }), {
      wrapper: wrapper(chat),
    });
    await waitFor(() => {
      expect(result.current.loaded).toBe(true);
    });
    const epoch = result.current.placement.epoch;
    const latest = Array.from({ length: 50 }, (_, i) => message(C, 1001 + i));
    chat.stored.set(C, [...(chat.stored.get(C) ?? []), ...latest]);
    chat.frontier.set(C, 1000n);
    act(() => {
      chat.patch(C, { messagesVersion: 1, lastSeq: 1050n });
    });
    await waitFor(() => {
      expect(result.current.entries.at(-1)?.key).toBe('m:m-1050');
    });
    // Placed anew at the newest messages: the rows left below the gap are not shown with them.
    expect(result.current.placement.epoch).toBeGreaterThan(epoch);
    expect(result.current.entries.at(0)?.key).toBe('m:m-1001');
    expect(result.current.hasNewer).toBe(false);
    // New messages after that appear as usual.
    chat.stored.get(C)?.push(message(C, 1051));
    act(() => {
      chat.patch(C, { messagesVersion: 2, lastSeq: 1051n });
    });
    await waitFor(() => {
      expect(result.current.entries.at(-1)?.key).toBe('m:m-1051');
    });
  });

  test('a reader scrolled up when the gap is skipped keeps the place; the newest come on request', async () => {
    const chat = setUp(60, 0);
    const { result } = renderHook(() => useTimeline(C, { pageSize: 50 }), {
      wrapper: wrapper(chat),
    });
    await waitFor(() => {
      expect(result.current.loaded).toBe(true);
    });
    const first = result.current.firstItemIndex;
    act(() => {
      result.current.setVisibleRange(first + 5, first + 10);
    });
    chat.stored.set(C, [
      ...(chat.stored.get(C) ?? []),
      ...Array.from({ length: 50 }, (_, i) => message(C, 1001 + i)),
    ]);
    chat.frontier.set(C, 1000n);
    act(() => {
      chat.patch(C, { messagesVersion: 1, lastSeq: 1050n });
    });
    await waitFor(() => {
      expect(result.current.hasNewer).toBe(true);
    });
    expect(result.current.entries.at(0)?.key).toBe('m:m-11');
    expect(result.current.entries.at(-1)?.key).toBe('m:m-60');
    act(() => {
      result.current.loadNewer();
    });
    await waitFor(() => {
      expect(result.current.entries.at(-1)?.key).toBe('m:m-1050');
    });
    expect(result.current.hasNewer).toBe(false);
  });

  test('a reader on old rows keeps the place when a live row lies above the skipped gap', async () => {
    // The window holds 11..60 and a live message, 1100, stored before the engine skipped the
    // gap (its latest page 1051..1100, the frontier 1050): only that row is still held.
    const chat = setUp(60, 0);
    const { result } = renderHook(() => useTimeline(C, { pageSize: 50 }), {
      wrapper: wrapper(chat),
    });
    await waitFor(() => {
      expect(result.current.loaded).toBe(true);
    });
    chat.stored.get(C)?.push(message(C, 1100));
    act(() => {
      chat.patch(C, { messagesVersion: 1, lastSeq: 1100n });
    });
    await waitFor(() => {
      expect(result.current.entries.at(-1)?.key).toBe('m:m-1100');
    });
    const first = result.current.firstItemIndex;
    const firstKey = result.current.entries.at(0)?.key;
    act(() => {
      result.current.setVisibleRange(first + 5, first + 10);
    });
    chat.stored.set(C, [
      ...(chat.stored.get(C) ?? []).filter((m) => m.seq <= 60n),
      ...Array.from({ length: 50 }, (_, i) => message(C, 1051 + i)),
    ]);
    chat.frontier.set(C, 1050n);
    act(() => {
      chat.patch(C, { messagesVersion: 2 });
    });
    await waitFor(() => {
      expect(result.current.hasNewer).toBe(true);
    });
    // The rows the reader is on stay where they were; nothing above the gap is drawn below them.
    expect(result.current.firstItemIndex).toBe(first);
    expect(result.current.entries.at(0)?.key).toBe(firstKey);
    expect(result.current.entries.at(-1)?.key).toBe('m:m-60');
    act(() => {
      result.current.loadNewer();
    });
    await waitFor(() => {
      expect(result.current.entries.at(-1)?.key).toBe('m:m-1100');
    });
    expect(result.current.hasNewer).toBe(false);
  });

  test('a jump near the newest messages ends once the reader sees the newest one', async () => {
    const chat = setUp(300, 0);
    const { result } = renderHook(() => useTimeline(C, { start: { at: 'seq', seq: 290n } }), {
      wrapper: wrapper(chat),
    });
    await waitFor(() => {
      expect(result.current.jump?.state).toBe('shown');
    });
    expect(result.current.hasNewer).toBe(false);
    act(() => {
      result.current.markSeen(295n);
    });
    expect(chat.reads).toEqual([]);
    act(() => {
      result.current.markSeen(300n);
    });
    expect(result.current.jump).toBeUndefined();
    expect(result.current.placement.key).toBe('m:m-290');
    expect(chat.reads).toEqual([[C, 300n]]);
  });
});

test('the title counter follows the notify level', () => {
  const unread = { unread: 3n };
  expect(countsAsUnread(conversationView('a', unread))).toBe(true);
  expect(countsAsUnread(conversationView('a', { ...unread, muted: true }))).toBe(false);
  expect(countsAsUnread(conversationView('a', { ...unread, notifyLevel: 'none' }))).toBe(false);
  expect(countsAsUnread(conversationView('a', { ...unread, notifyLevel: 'mentions' }))).toBe(false);
  expect(
    countsAsUnread(conversationView('a', { ...unread, notifyLevel: 'mentions', mentionCount: 1 })),
  ).toBe(true);
  expect(
    countsAsUnread(
      conversationView('a', { ...unread, notifyLevel: 'mentions', everyoneMention: true }),
    ),
  ).toBe(true);
  expect(
    countsAsUnread(
      conversationView('a', {
        ...unread,
        notifyLevel: 'none',
        mentionCount: 1,
        everyoneMention: true,
      }),
    ),
  ).toBe(false);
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
