// A message link followed twice (P20 (gi)): the second click names the address already shown, so
// the router would not move; the open timeline is asked to jump again instead.
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  Outlet,
  RouterProvider,
} from '@tanstack/react-router';
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, expect, test } from 'vitest';
import { Body } from '../../src/features/timeline/Body.tsx';
import { onJumpAgain } from '../../src/features/timeline/target.ts';

afterEach(cleanup);

const ID = '0193a2b4-0000-7000-8000-0000000000c1';

test('a message link to the address already shown jumps again; another one is followed', async () => {
  const origin = window.location.origin;
  const body = `[same](${origin}/chat/${ID}?seq=5) [other](${origin}/chat/${ID}?seq=7)`;
  const root = createRootRoute({ component: Outlet });
  const chat = createRoute({
    getParentRoute: () => root,
    path: '/chat/$conversationId',
    component: () => <Body body={body} />,
  });
  const router = createRouter({
    routeTree: root.addChildren([chat]),
    history: createMemoryHistory({ initialEntries: [`/chat/${ID}?seq=5`] }),
  });
  const requests: [string, bigint][] = [];
  const stop = onJumpAgain((id, seq) => requests.push([id, seq]));
  try {
    await act(async () => {
      render(<RouterProvider router={router} />);
      await router.load();
    });
    await userEvent.click(await screen.findByRole('link', { name: 'same' }));
    expect(requests).toEqual([[ID, 5n]]);
    expect(router.state.location.search).toEqual({ seq: 5 });

    await userEvent.click(screen.getByRole('link', { name: 'other' }));
    expect(requests).toHaveLength(1);
    await waitFor(() => {
      expect(String((router.state.location.search as { seq?: unknown }).seq)).toBe('7');
    });
    expect(router.state.location.pathname).toBe(`/chat/${ID}`);
  } finally {
    stop();
  }
});
