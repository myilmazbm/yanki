// A message link followed twice (P20 (gi)): the second click names the address already shown, so
// the router would not move; the open timeline is asked to jump again instead. A meeting's link
// (P43 b) stays in the tab: it is left for the calls chunk, and the address does not change.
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
import { MEETING_LINK_KEY } from '../../src/platform/meetingLink.ts';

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

test("a meeting's link is left in this tab with its secret; the address and the history stay", async () => {
  const origin = window.location.origin;
  const secret = 'q2V0LXNlY3JldC1vZi1hLXRlc3QtbWVldGluZy1saW5rLTA';
  const call = '0193a2b4-0000-7000-8000-0000000000f1';
  const body = `[meeting](${origin}/meet/${call}#${secret})`;
  const root = createRootRoute({ component: Outlet });
  const chat = createRoute({
    getParentRoute: () => root,
    path: '/chat/$conversationId',
    component: () => <Body body={body} />,
  });
  const router = createRouter({
    routeTree: root.addChildren([chat]),
    history: createMemoryHistory({ initialEntries: [`/chat/${ID}`] }),
  });
  let told = 0;
  const count = (): void => {
    told += 1;
  };
  addEventListener(MEETING_LINK_KEY, count);
  try {
    await act(async () => {
      render(<RouterProvider router={router} />);
      await router.load();
    });
    const link = await screen.findByRole('link', { name: 'meeting' });
    // Not a new tab (nor the desktop shell's system browser, which takes only `target=_blank`).
    expect(link.getAttribute('target')).toBeNull();
    const followed = link.dispatchEvent(
      new MouseEvent('click', { bubbles: true, cancelable: true, button: 0 }),
    );
    expect(followed).toBe(false);
    expect(window.sessionStorage.getItem(MEETING_LINK_KEY)).toBe(`/meet/${call}#${secret}`);
    expect(told).toBe(1);
    expect(router.state.location.href).toBe(`/chat/${ID}`);
    expect(router.history.length).toBe(1);
  } finally {
    removeEventListener(MEETING_LINK_KEY, count);
    window.sessionStorage.clear();
  }
});
