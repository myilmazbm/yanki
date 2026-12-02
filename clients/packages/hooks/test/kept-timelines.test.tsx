import { act, renderHook, waitFor } from '@testing-library/react';
import { StrictMode } from 'react';
import type { ReactNode } from 'react';
import { describe, expect, test } from 'vitest';
import { ChatClientProvider, useTimeline } from '../src/index.js';
import type { Timeline, TimelineOptions } from '../src/index.js';
import { KeptTimelines } from '../src/keptTimelines.js';
import { conversationView, FakeChat, message, outboxEntry, SELF } from './fake-client.js';

// The windows of the conversations opened last stay in memory (plan-v1 section 6, "channel switch
// from memory"): a revisit has its rows in the first commit, and never a state the store no
// longer holds.

const C = 'conv';

function setUp(stored: number) {
  const chat = new FakeChat();
  chat.put(conversationView(C, { lastSeq: BigInt(stored), lastReadSeq: BigInt(stored) }));
  chat.stored.set(
    C,
    Array.from({ length: stored }, (_, i) => message(C, i + 1)),
  );
  // Every read of the device's messages, to see a revisit that reads none.
  const reads = { count: 0 };
  const read = chat.client.messageViews.bind(chat.client);
  chat.client.messageViews = (id, query) => {
    reads.count += 1;
    return read(id, query);
  };
  return { chat, reads };
}

function wrapper(chat: FakeChat, strict = false) {
  return function Wrapper({ children }: { children: ReactNode }) {
    const tree = <ChatClientProvider client={chat.client}>{children}</ChatClientProvider>;
    return strict ? <StrictMode>{tree}</StrictMode> : tree;
  };
}

/** Mounts the timeline; `renders` holds every snapshot a render returned, the first one first. */
function open(chat: FakeChat, options: TimelineOptions = {}, strict = false) {
  const renders: Timeline[] = [];
  const hook = renderHook(
    () => {
      const timeline = useTimeline(C, options);
      renders.push(timeline);
      return timeline;
    },
    { wrapper: wrapper(chat, strict) },
  );
  return { ...hook, renders };
}

async function opened(chat: FakeChat, options: TimelineOptions = {}, strict = false) {
  const view = open(chat, options, strict);
  await waitFor(() => {
    expect(view.result.current.loaded).toBe(true);
  });
  await act(() => Promise.resolve());
  return view;
}

const seqs = (timeline: Timeline) =>
  timeline.entries.map((e) => (e.kind === 'message' ? Number(e.message.seq) : e.key));

describe('kept timeline windows', () => {
  test('a revisit has its rows in the first snapshot, without a read of the store, and follows the store from then on', async () => {
    for (const strict of [false, true]) {
      const { chat, reads } = setUp(80);
      const first = await opened(chat, {}, strict);
      const shown = first.result.current.entries;
      first.unmount();

      const before = reads.count;
      const again = open(chat, {}, strict);
      await act(() => Promise.resolve());
      expect(again.renders[0]?.loaded).toBe(true);
      expect(again.renders[0]?.entries).toEqual(shown);
      expect(again.renders[0]?.hasNewer).toBe(false);
      expect(reads.count).toBe(before);

      // A started window again: a new message is read and shown.
      chat.stored.get(C)?.push(message(C, 81));
      act(() => {
        chat.patch(C, { messagesVersion: 1, lastSeq: 81n });
      });
      await waitFor(() => {
        expect(seqs(again.result.current).at(-1)).toBe(81);
      });
      again.unmount();
    }
  });

  test('a message that arrived, was edited or was deleted while kept is never shown in its old state', async () => {
    const changes: Record<string, (chat: FakeChat) => void> = {
      arrived: (chat) => chat.stored.get(C)?.push(message(C, 81)),
      edited: (chat) => {
        const stored = chat.stored.get(C) ?? [];
        stored[79] = { ...message(C, 80), body: 'edited', rev: 1n };
      },
      deleted: (chat) => {
        const stored = chat.stored.get(C) ?? [];
        stored[79] = { ...message(C, 80), body: '', deletedAt: 1 };
      },
    };
    for (const [name, change] of Object.entries(changes)) {
      const { chat } = setUp(80);
      const first = await opened(chat);
      first.unmount();
      change(chat);
      act(() => {
        chat.patch(C, { messagesVersion: 1 });
      });
      // The kept window is not used: the revisit is placed from the store, as a first open.
      const again = open(chat);
      expect(again.renders[0]?.loaded, name).toBe(false);
      await waitFor(() => {
        expect(again.result.current.loaded).toBe(true);
      });
      const newest = again.result.current.entries.at(-1);
      const view = newest?.kind === 'message' ? newest.view : undefined;
      if (name === 'arrived') expect(view?.seq, name).toBe(81n);
      if (name === 'edited') expect(view?.displayBody, name).toBe('edited');
      if (name === 'deleted') expect(view?.stored?.deletedAt, name).toBe(1);
      again.unmount();
    }
  });

  test("the screen's own state goes with the window: found again on a revisit, gone with a changed window", async () => {
    const { chat } = setUp(80);
    const first = await opened(chat);
    const state = first.result.current.listState;
    if (state === undefined) throw new Error('no list state');
    state.current = 'measured';
    first.unmount();

    const again = open(chat);
    expect(again.renders[0]?.listState).toBe(state);
    expect(again.renders[0]?.listState?.current).toBe('measured');
    again.unmount();

    // A message arrived while kept: a new window, whose state is its own and empty.
    chat.stored.get(C)?.push(message(C, 81));
    act(() => {
      chat.patch(C, { messagesVersion: 1, lastSeq: 81n });
    });
    const changed = open(chat);
    expect(changed.renders[0]?.listState).not.toBe(state);
    expect(changed.renders[0]?.listState?.current).toBeUndefined();
  });

  test('a pending send is shown across a revisit; one that was stored or failed meanwhile is read again', async () => {
    const { chat } = setUp(10);
    const pending = outboxEntry(C, 'mine', 1);
    chat.patch(C, { outbox: [pending] });
    const first = await opened(chat);
    first.unmount();

    const again = open(chat);
    expect(again.renders[0]?.entries.at(-1)?.key).toBe('c:mine');
    expect(again.renders[0]?.entries.at(-1)?.kind).toBe('pending');
    again.unmount();

    // It failed while kept: the window is read again (the failed row comes from the store).
    act(() => {
      chat.patch(C, { outbox: [{ ...pending, state: 'failed' }] });
    });
    const failed = open(chat);
    expect(failed.renders[0]?.loaded).toBe(false);
    await waitFor(() => {
      const last = failed.result.current.entries.at(-1);
      expect(last?.kind === 'pending' && last.entry.state).toBe('failed');
    });
    failed.unmount();

    // It was stored while kept: read again, the row is the stored message.
    chat.stored.get(C)?.push({ ...message(C, 11, SELF), clientMsgId: 'mine' });
    act(() => {
      chat.patch(C, { outbox: [], messagesVersion: 1, lastSeq: 11n });
    });
    const stored = open(chat);
    expect(stored.renders[0]?.loaded).toBe(false);
    await waitFor(() => {
      expect(stored.result.current.entries.at(-1)?.kind).toBe('message');
    });
    expect(stored.result.current.entries.at(-1)?.key).toBe('c:mine');
  });

  test('a revisit opens where a first open would: the newest page, no jump, never at an unread boundary', async () => {
    const { chat } = setUp(300);
    // A window grown upwards and left at the newest messages: the revisit shows the newest page.
    const grown = await opened(chat, { pageSize: 50 });
    act(() => {
      grown.result.current.loadOlder();
    });
    await waitFor(() => {
      expect(grown.result.current.entries).toHaveLength(100);
    });
    grown.unmount();
    const again = open(chat, { pageSize: 50 });
    const first = again.renders[0];
    expect(first?.loaded).toBe(true);
    expect(first && seqs(first)).toEqual(Array.from({ length: 50 }, (_, i) => 251 + i));
    expect(first?.placement.key).toBeUndefined();
    expect(first?.hasOlder).toBe(true);
    expect(first?.jump).toBeUndefined();
    // A jump left behind (the window does not reach the newest messages): not kept.
    act(() => {
      again.result.current.jumpTo(40n);
    });
    await waitFor(() => {
      expect(again.result.current.jump?.state).toBe('shown');
    });
    again.unmount();
    const afterJump = open(chat, { pageSize: 50 });
    expect(afterJump.renders[0]?.loaded).toBe(false);
    await waitFor(() => {
      expect(afterJump.result.current.loaded).toBe(true);
    });
    afterJump.unmount();
    // Unread messages: the conversation opens at its first unread one, from the store.
    const unread = open(chat, { pageSize: 50, start: { at: 'unread', after: 280n } });
    expect(unread.renders[0]?.loaded).toBe(false);
    await waitFor(() => {
      expect(unread.result.current.placement.key).toBe('m:m-281');
    });
  });

  test('nothing is kept across a change of user, or for a conversation that left the store', async () => {
    const { chat } = setUp(10);
    const first = await opened(chat);
    first.unmount();
    act(() => {
      chat.publish({ userId: 'another-user' });
    });
    act(() => {
      chat.publish({ userId: SELF });
    });
    const afterUser = open(chat);
    expect(afterUser.renders[0]?.loaded).toBe(false);
    await waitFor(() => {
      expect(afterUser.result.current.loaded).toBe(true);
    });
    afterUser.unmount();

    // The conversation left the store (left, deleted, a reset) and came back at the same version.
    const view = chat.client.store.conversation(C);
    const fake = chat as unknown as { views: Map<string, unknown> };
    act(() => {
      fake.views.delete(C);
      chat.publish({});
    });
    act(() => {
      if (view !== undefined) chat.put(view);
    });
    const afterReset = open(chat);
    expect(afterReset.renders[0]?.loaded).toBe(false);
  });

  test('nothing is kept across a change of client: a new client with the same rows reads its own store', async () => {
    const a = setUp(10);
    const first = await opened(a.chat);
    first.unmount();

    const b = setUp(10);
    const again = open(b.chat);
    expect(again.renders[0]?.loaded).toBe(false);
    await waitFor(() => {
      expect(again.result.current.loaded).toBe(true);
    });
    expect(b.reads.count).toBeGreaterThan(0);
    again.unmount();
  });
});

describe('the kept windows cache', () => {
  test('keeps at most its bound, the least recently kept goes first; it listens only while it keeps', () => {
    const chat = new FakeChat();
    const listening = () => (chat as unknown as { listeners: Set<unknown> }).listeners.size;
    for (const id of ['a', 'b', 'c']) chat.put(conversationView(id));
    const kept = new KeptTimelines<string>(chat.client.store, 2);
    const stamp = { version: 0, outbox: [] };
    kept.put('a', 'a', 'A', stamp);
    kept.put('b', 'b', 'B', stamp);
    kept.put('a', 'a', 'A', stamp);
    kept.put('c', 'c', 'C', stamp);
    expect(kept.size).toBe(2);
    expect(kept.take('b')).toBeUndefined();
    expect(listening()).toBe(1);
    expect(kept.take('a')).toBe('A');
    expect(kept.take('a')).toBeUndefined();
    // A change of `c` drops it; with nothing kept the store listener goes.
    chat.patch('c', { messagesVersion: 1 });
    expect(kept.size).toBe(0);
    expect(listening()).toBe(0);
  });
});
