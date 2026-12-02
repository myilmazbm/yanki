// The Activity list leaves out an item whose message is deleted, or whose delete waits in the
// queue (P20 (gm)), or a mention whose message no longer mentions the user or everyone (P20 (hc)
// (3)); the engine's log is not changed. An item passed unseen reads unread (P20 (hc) (1)).
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  RouterProvider,
} from '@tanstack/react-router';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import type { ActivityKind, ActivityView, StoredMessage } from '@yanki/core';
import { afterEach, beforeEach, expect, test } from 'vitest';
import { ActivityPage } from '../../src/features/activity/ActivityPage.tsx';
import {
  CONVERSATION,
  FakeChat,
  message,
  OTHER,
  providers,
  SELF,
  viewOf,
} from '../timeline/chat.tsx';

beforeEach(() => {
  window.scrollTo = () => undefined;
});
afterEach(cleanup);

function item(stored: StoredMessage, order: number, pending = false): ActivityView {
  return {
    item: {
      messageId: stored.id,
      conversationId: CONVERSATION,
      seq: stored.seq,
      kind: 'mention',
      senderId: OTHER,
      createdAt: stored.createdAt,
      order,
    },
    message: {
      ...viewOf({ ...stored, mentions: { userIds: [SELF], everyone: false } }),
      ...(pending ? { pending: ['delete' as const] } : {}),
    },
  };
}

function showActivity(chat: FakeChat): void {
  const root = createRootRoute();
  const activity = createRoute({
    getParentRoute: () => root,
    path: 'activity',
    component: ActivityPage,
  });
  const conversation = createRoute({ getParentRoute: () => root, path: 'chat/$conversationId' });
  const router = createRouter({
    routeTree: root.addChildren([activity, conversation]),
    history: createMemoryHistory({ initialEntries: ['/activity'] }),
  });
  const Providers = providers(chat);
  render(
    <Providers>
      <RouterProvider router={router} />
    </Providers>,
  );
}

async function shownRows(): Promise<HTMLElement[]> {
  return within(await screen.findByRole('list')).getAllByRole('listitem');
}

function replyItem(
  stored: StoredMessage,
  order: number,
  kind: ActivityKind,
  unseen = false,
): ActivityView {
  return {
    item: {
      messageId: stored.id,
      conversationId: CONVERSATION,
      seq: stored.seq,
      kind,
      parentId: message(1).id,
      senderId: OTHER,
      createdAt: stored.createdAt,
      order,
      ...(unseen ? { unseen: true } : {}),
    },
    message: viewOf(stored),
  };
}

test('an item whose message is deleted, or whose delete is queued, is not listed', async () => {
  const chat = new FakeChat();
  chat.activity = [
    item(message(4, { body: 'kept' }), 4),
    item(message(3, { body: '', deletedAt: 1 }), 3),
    item(message(2, { body: 'queued delete' }), 2, true),
  ];
  showActivity(chat);
  const rows = await shownRows();
  expect(rows).toHaveLength(1);
  expect(rows.at(0)?.textContent).toContain('kept');
});

test('a reply passed unseen reads unread below the cursor until its item is opened', async () => {
  const chat = new FakeChat();
  // The channel was read to its end (the cursor passed both replies).
  chat.patch({ type: 'channel', lastSeq: 3n, lastReadSeq: 3n });
  const mentions = { userIds: [SELF], everyone: false };
  chat.activity = [
    replyItem(
      message(3, { parentId: message(1).id, mentions, body: 'unseen' }),
      2,
      'mention',
      true,
    ),
    replyItem(message(2, { parentId: message(1).id, mentions, body: 'drawn' }), 1, 'mention'),
  ];
  showActivity(chat);
  const [unseen, drawn] = await shownRows();
  expect(unseen?.textContent).toContain('okunmadı');
  expect(drawn?.textContent).not.toContain('okunmadı');
  if (unseen === undefined) throw new Error('no item');
  fireEvent.click(within(unseen).getByRole('link'));
  expect(chat.seenNotes).toEqual([message(3).id]);
});

test('a mention an edit removed is not listed; everyone and a reply to the user stay', async () => {
  const chat = new FakeChat();
  const none = { userIds: [], everyone: false };
  chat.activity = [
    replyItem(message(4, { body: 'edited away', mentions: none }), 4, 'mention'),
    replyItem(
      message(3, { body: 'everyone', mentions: { userIds: [], everyone: true } }),
      3,
      'mention',
    ),
    replyItem(message(2, { body: 'to you' }), 2, 'threadReply'),
  ];
  showActivity(chat);
  const rows = await shownRows();
  expect(rows.map((row) => row.textContent)).toEqual([
    expect.stringContaining('everyone'),
    expect.stringContaining('to you'),
  ]);
});
