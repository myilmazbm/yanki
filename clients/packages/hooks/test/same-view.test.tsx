// m4-timeline-file-state: a row is drawn again whenever something it shows changed, at the same
// rev too (`sameView`). The defect it closes: a file message's Ack stores the upload's states (an
// estimate, rev 0); the own MessageAppended stores the exact ones at the same rev; the window kept
// the estimate's view and the row stayed "scanning" without its opener (m4-shell-files-flow).
import { act, renderHook, waitFor } from '@testing-library/react';
import type { ReactNode } from 'react';
import type { StoredAttachment, StoredMessage } from '@yanki/core';
import { describe, expect, test } from 'vitest';
import { ChatClientProvider, useTimeline } from '../src/index.js';
import { sameView } from '../src/timeline.js';
import { conversationView, FakeChat, message, outboxEntry, SELF, viewOf } from './fake-client.js';

const C = 'conv';

function wrapper(chat: FakeChat) {
  return function Wrapper({ children }: { children: ReactNode }) {
    return <ChatClientProvider client={chat.client}>{children}</ChatClientProvider>;
  };
}

/** A conversation with two messages of the other person, the timeline open at its end. */
async function opened() {
  const chat = new FakeChat();
  chat.put(conversationView(C, { lastSeq: 2n }));
  chat.stored.set(C, [message(C, 1), message(C, 2)]);
  const hook = renderHook(() => useTimeline(C), { wrapper: wrapper(chat) });
  await waitFor(() => {
    expect(hook.result.current.loaded).toBe(true);
  });
  return { chat, result: hook.result };
}

/** The own send `mine` goes out and its Ack stores `acked` (seq 3, rev 0). */
async function sendAndAck(
  chat: FakeChat,
  result: { current: ReturnType<typeof useTimeline> },
  acked: StoredMessage,
  entry: Partial<ReturnType<typeof outboxEntry>>,
) {
  act(() => {
    chat.patch(C, { outbox: [{ ...outboxEntry(C, 'mine', 1), ...entry }] });
  });
  chat.stored.get(C)?.push(acked);
  act(() => {
    chat.patch(C, { outbox: [], messagesVersion: 1, lastSeq: 3n });
  });
  await waitFor(() => {
    expect(result.current.entries.at(-1)?.kind).toBe('message');
  });
}

/** The own MessageAppended: the store's row of seq 3 becomes `exact`, at the same rev; a re-read follows. */
function applyEvent(chat: FakeChat, exact: StoredMessage) {
  const stored = chat.stored.get(C) ?? [];
  stored[stored.length - 1] = exact;
  const version = chat.client.store.conversation(C)?.messagesVersion ?? 0;
  act(() => {
    chat.patch(C, { messagesVersion: version + 1 });
  });
}

const PICTURE: StoredAttachment = {
  id: 'a1',
  name: 'manzara.png',
  mediaType: 'image/png',
  size: 1234,
  width: 640,
  height: 360,
};

describe('a row shows the stored state of its message, at the same rev too', () => {
  test("a file message's exact state replaces the Ack's estimate at rev 0", async () => {
    const { chat, result } = await opened();
    const own = { ...message(C, 3, SELF), clientMsgId: 'mine', body: '', kind: 2 };
    // The Ack: the upload's states (scanning, no preview yet).
    await sendAndAck(
      chat,
      result,
      { ...own, attachments: [{ ...PICTURE }] },
      {
        body: '',
        attachments: [{ ...PICTURE }],
      },
    );
    const before = result.current.entries;
    const ack = before.at(-1);
    expect(ack?.kind === 'message' ? ack.view.attachments?.[0] : undefined).toEqual(PICTURE);

    // The own event, read under the send's lock: clean, with its preview, still rev 0.
    applyEvent(chat, { ...own, attachments: [{ ...PICTURE, state: 1, hasPreview: true }] });
    await waitFor(() => {
      const last = result.current.entries.at(-1);
      expect(last?.kind === 'message' ? last.view.attachments?.[0] : undefined).toMatchObject({
        state: 1,
        hasPreview: true,
      });
    });
    const last = result.current.entries.at(-1);
    expect(last?.kind === 'message' && last.message === last.view.stored).toBe(true);
    expect(last?.key).toBe('c:mine');
    // The rows that did not change keep their objects (their memoized rows do not render again).
    for (let i = 0; i < 2; i++) expect(result.current.entries[i]).toBe(before[i]);
  });

  test("an own @everyone mention's row stays a stored, own row that matches the store", async () => {
    // docs/m3-pilot.md section 5, finding 14 (the actions mount only for a stored row): by the
    // window alone, the Ack's state and the event's at rev 0 lead to a stored own row both times.
    const { chat, result } = await opened();
    const mentions = { userIds: [], everyone: true };
    const own = { ...message(C, 3, SELF), clientMsgId: 'mine', body: '@herkes', mentions };
    await sendAndAck(chat, result, own, { body: '@herkes', mentions });
    const acked = result.current.entries.at(-1);
    expect(acked?.kind).toBe('message');
    expect(acked?.kind === 'message' && acked.own).toBe(true);

    // The event carries the same state: the row keeps its entry (nothing to draw again).
    applyEvent(chat, { ...own, mentions: { userIds: [], everyone: true } });
    // Let the re-read run (the fake store answers at once).
    await act(() => new Promise((resolve) => setTimeout(resolve, 50)));
    expect(result.current.entries.at(-1)).toBe(acked);

    // The event carries a state that differs at the same rev (a later time): the row takes it.
    const exact = { ...own, createdAt: 99, mentions: { userIds: [], everyone: true } };
    applyEvent(chat, exact);
    await waitFor(() => {
      const last = result.current.entries.at(-1);
      expect(last?.kind === 'message' ? last.message.createdAt : undefined).toBe(99);
    });
    const last = result.current.entries.at(-1);
    expect(last?.kind).toBe('message');
    expect(last?.kind === 'message' && last.own).toBe(true);
    expect(last?.kind === 'message' ? last.view.stored : undefined).toEqual(exact);
    expect(last?.key).toBe('c:mine');
  });
});

describe('sameView', () => {
  const base: Required<StoredMessage> = {
    id: 'm-1',
    conversationId: C,
    seq: 1n,
    rev: 0n,
    senderId: SELF,
    clientMsgId: 'c-1',
    body: 'body',
    metadata: '{}',
    createdAt: 10,
    deletedAt: 20,
    parentId: 'root',
    kind: 2,
    editedAt: 15,
    mentions: { userIds: ['u'], everyone: false },
    reactions: [{ emoji: '👍', count: 1, userIds: ['u'] }],
    deletedByModerator: false,
    attachments: [{ ...PICTURE, placeholder: 'LEHV6nWB2yk8', state: 1, hasPreview: true }],
  };
  const copy = (m: StoredMessage): StoredMessage => structuredClone(m);

  test('a copy of the same state is the same view (the row is not drawn again)', () => {
    expect(sameView(viewOf(base), viewOf(copy(base)))).toBe(true);
  });

  test('every stored field that differs at the same rev makes another view', () => {
    // Typed over every field: a field added to StoredMessage needs a line here too.
    const other: { [K in keyof Required<StoredMessage>]: StoredMessage[K] } = {
      id: 'm-2',
      conversationId: 'other',
      seq: 2n,
      rev: 1n,
      senderId: 'someone',
      clientMsgId: 'c-2',
      body: 'edited',
      metadata: '',
      createdAt: 11,
      deletedAt: undefined,
      parentId: undefined,
      kind: 0,
      editedAt: undefined,
      mentions: { userIds: ['u'], everyone: true },
      reactions: [],
      deletedByModerator: true,
      attachments: undefined,
    };
    for (const key of Object.keys(other) as (keyof StoredMessage)[]) {
      const changed = { ...copy(base), [key]: other[key] };
      expect([key, sameView(viewOf(base), viewOf(changed))]).toEqual([key, false]);
    }
  });

  test('every field of a file that differs makes another view (the estimate and the exact state)', () => {
    const other: { [K in keyof Required<StoredAttachment>]: StoredAttachment[K] } = {
      id: 'a2',
      name: 'other.png',
      mediaType: 'image/jpeg',
      size: 1,
      width: 1,
      height: 1,
      placeholder: undefined,
      state: undefined,
      hasPreview: undefined,
    };
    const file = base.attachments[0];
    if (file === undefined) throw new Error('no file');
    for (const key of Object.keys(other) as (keyof StoredAttachment)[]) {
      const changed = { ...copy(base), attachments: [{ ...file, [key]: other[key] }] };
      expect([key, sameView(viewOf(base), viewOf(changed))]).toEqual([key, false]);
    }
  });
});
