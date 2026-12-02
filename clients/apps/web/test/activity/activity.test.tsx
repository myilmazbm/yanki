// The Activity list leaves out an item whose message is deleted, or whose delete waits in the
// queue (P20 (gm)); the engine's log is not changed.
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  RouterProvider,
} from '@tanstack/react-router';
import { cleanup, render, screen, within } from '@testing-library/react';
import type { ActivityView, StoredMessage } from '@yanki/core';
import { afterEach, beforeEach, expect, test } from 'vitest';
import { ActivityPage } from '../../src/features/activity/ActivityPage.tsx';
import { CONVERSATION, FakeChat, message, OTHER, providers, viewOf } from '../timeline/chat.tsx';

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
    message: { ...viewOf(stored), ...(pending ? { pending: ['delete' as const] } : {}) },
  };
}

test('an item whose message is deleted, or whose delete is queued, is not listed', async () => {
  const chat = new FakeChat();
  chat.activity = [
    item(message(4, { body: 'kept' }), 4),
    item(message(3, { body: '', deletedAt: 1 }), 3),
    item(message(2, { body: 'queued delete' }), 2, true),
  ];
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
  const list = await screen.findByRole('list');
  const rows = within(list).getAllByRole('listitem');
  expect(rows).toHaveLength(1);
  expect(rows.at(0)?.textContent).toContain('kept');
});
