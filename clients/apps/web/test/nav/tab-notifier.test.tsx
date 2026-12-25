// The browser tab's notifications are a lazy part drawn in the page's first idle period
// (settings/TabNotifier.tsx): the starting point is what the device held at the tab notifier's
// first render, so a message that arrives before the part's code is announced, and what the
// device caught up on before is not. Code that failed to load is tried again later and starts from
// the store as it is then.
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  Outlet,
  RouterProvider,
} from '@tanstack/react-router';
import { act, cleanup, render, waitFor } from '@testing-library/react';
import { afterEach, beforeAll, beforeEach, expect, test, vi } from 'vitest';
import { pagePush } from '../../src/features/settings/push/usePush.ts';
import { TabNotifier } from '../../src/features/settings/TabNotifier.tsx';
import { setNotifyPrefs } from '../../src/features/settings/notifyPrefs.ts';
import { notificationsPart } from '../../src/features/settings/parts.ts';
import { CONVERSATION, FakeChat, message, providers, SELF } from '../timeline/chat.tsx';

const shown: { title: string; body: string | undefined; options: unknown; closed: boolean }[] = [];

class FakeNotification extends EventTarget {
  static permission: NotificationPermission = 'granted';
  onclick: (() => void) | null = null;
  private readonly entry: (typeof shown)[number];
  constructor(title: string, options?: NotificationOptions) {
    super();
    this.entry = { title, body: options?.body, options, closed: false };
    shown.push(this.entry);
  }
  close(): void {
    this.entry.closed = true;
    this.dispatchEvent(new Event('close'));
  }
}

const original = globalThis.Notification;
beforeAll(async () => {
  // The notifications part is a lazy part: its module is transformed (with the React Compiler) on
  // first import, which on a slow runner can take longer than a wait's second. Loaded here first, so
  // the waits below are for the part's behaviour, not the transform; the part still loads on idle.
  await import('../../src/features/settings/notifications.tsx');
});
/** The page's idle periods, run by the test. */
const idleCallbacks: (() => void)[] = [];
beforeEach(() => {
  shown.length = 0;
  idleCallbacks.length = 0;
  window.requestIdleCallback = (callback: IdleRequestCallback) => {
    idleCallbacks.push(() => {
      callback({ didTimeout: false, timeRemaining: () => 50 });
    });
    return idleCallbacks.length;
  };
  globalThis.Notification = FakeNotification as unknown as typeof Notification;
  setNotifyPrefs(SELF, { enabled: true, content: 'full' });
});
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  setNotifyPrefs(SELF, { enabled: false });
  globalThis.Notification = original;
  // jsdom has none: the app falls back to a timer there.
  Reflect.deleteProperty(window, 'requestIdleCallback');
});

function renderTab(chat: FakeChat) {
  const root = createRootRoute({
    component: () => (
      <>
        <TabNotifier />
        <Outlet />
      </>
    ),
  });
  const activity = createRoute({
    getParentRoute: () => root,
    path: 'activity',
    component: () => <main />,
  });
  const router = createRouter({
    routeTree: root.addChildren([activity]),
    history: createMemoryHistory({ initialEntries: ['/activity'] }),
  });
  const Providers = providers(chat);
  render(
    <Providers>
      <RouterProvider router={router} />
    </Providers>,
  );
}

test('a message that arrives before the notifications code is announced; the catch-up is not', async () => {
  const chat = new FakeChat();
  // What the device caught up on before the first render.
  chat.add(message(1, { body: 'caught up' }));
  renderTab(chat);
  // The tab notifier is drawn (the page title), the page has not been idle yet: the notifications
  // part is not drawn.
  await waitFor(() => {
    expect(idleCallbacks).toHaveLength(1);
  });
  chat.add(message(2, { body: 'arrived early' }));
  for (const run of idleCallbacks) run();

  await waitFor(() => {
    expect(shown).toHaveLength(1);
  });
  expect(shown[0]?.body).toBe('arrived early');

  chat.add(message(3, { body: 'arrived later' }));
  await waitFor(() => {
    expect(shown).toHaveLength(2);
  });
  expect(shown[1]?.body).toBe('arrived later');
});

/** Runs the page's idle periods asked for so far. */
async function runIdle(): Promise<void> {
  await act(async () => {
    for (const run of idleCallbacks.splice(0)) run();
    await Promise.resolve();
  });
}

test('code that failed is tried again later and starts then: what arrived meanwhile is not announced late', async () => {
  const preload = vi.spyOn(notificationsPart, 'preload').mockResolvedValueOnce(false);
  const chat = new FakeChat();
  renderTab(chat);
  await waitFor(() => {
    expect(idleCallbacks).toHaveLength(1);
  });
  chat.add(message(1, { body: 'arrived while the code was missing' }));
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
  try {
    await runIdle();
    expect(preload).toHaveBeenCalledTimes(1);
    // The next try waits 5 s, then an idle period.
    await act(async () => {
      await vi.advanceTimersByTimeAsync(5_000);
    });
    await vi.waitFor(() => {
      expect(idleCallbacks).toHaveLength(1);
    });
  } finally {
    vi.useRealTimers();
  }
  await runIdle();
  await waitFor(() => {
    expect(preload).toHaveBeenCalledTimes(2);
  });

  chat.add(message(2, { body: 'arrived later' }));
  await waitFor(() => {
    expect(shown).toHaveLength(1);
  });
  expect(shown[0]?.body).toBe('arrived later');
});

/** The page with its notifications part drawn. */
async function renderIdle(chat: FakeChat): Promise<void> {
  renderTab(chat);
  await waitFor(() => {
    expect(idleCallbacks).toHaveLength(1);
  });
  await runIdle();
}

const announced = { tag: CONVERSATION, renotify: true };

test("a conversation's later message replaces the earlier notification aloud; reading it closes it", async () => {
  const chat = new FakeChat();
  await renderIdle(chat);
  for (const seq of [1, 2]) {
    chat.add(message(seq));
    await waitFor(() => {
      expect(shown).toHaveLength(seq);
    });
  }
  expect(shown.map((entry) => entry.options)).toEqual([
    expect.objectContaining(announced),
    expect.objectContaining(announced),
  ]);

  // Read up to the message before it (another device): it stays; read: it goes.
  act(() => {
    chat.patch({ lastReadSeq: 1n });
  });
  expect(shown[1]?.closed).toBe(false);
  act(() => {
    chat.patch({ lastReadSeq: 2n });
  });
  expect(shown[1]?.closed).toBe(true);
});

test("while web push is on, the later message replaces aloud through the worker's registration too", async () => {
  // The third message was already announced by a push.
  const open = [{ data: { kind: 'message', messageId: message(3).id } }];
  const showNotification = vi.fn((_title: string, _options: object) => Promise.resolve());
  vi.spyOn(pagePush(), 'activeRegistration').mockReturnValue({
    showNotification,
    getNotifications: () => Promise.resolve(open),
  } as unknown as ServiceWorkerRegistration);
  const chat = new FakeChat();
  await renderIdle(chat);
  for (const seq of [1, 2, 3]) {
    chat.add(message(seq));
    await waitFor(() => {
      expect(showNotification).toHaveBeenCalledTimes(seq);
    });
  }
  const options = expect.objectContaining(announced) as unknown;
  expect(showNotification).toHaveBeenNthCalledWith(1, expect.anything(), options);
  expect(showNotification).toHaveBeenNthCalledWith(2, expect.anything(), options);
  expect(showNotification.mock.calls[2]?.[1]).not.toHaveProperty('renotify');
  expect(shown).toEqual([]);
});
