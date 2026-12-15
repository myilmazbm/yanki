// The calls' loader in the first load (features/calls/loader.tsx): below feature level 5, and at
// level 5 where the connection's Welcome does not announce calls (no media node), the calls chunk is
// never imported and nothing is drawn; where calls are announced it is imported once the page is
// idle and the entry is created for the running client, once, whatever reconnects follow.
import {
  createMemoryHistory,
  createRootRoute,
  createRouter,
  RouterProvider,
} from '@tanstack/react-router';
import { cleanup, render, waitFor } from '@testing-library/react';
import { CALLS_FEATURE_LEVEL } from '@yanki/core/calls';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { CALLS_LEVEL, CallsGate } from '../../src/features/calls/loader.tsx';
import { ServicesProvider } from '../../src/platform/services.tsx';
import type { AppServices } from '../../src/platform/services.tsx';
import { FakeChat, providers } from '../timeline/chat.tsx';

const chunk = vi.hoisted(() => ({ imported: 0, started: [] as unknown[] }));

vi.mock('../../src/features/calls/calls.lazy.tsx', () => {
  chunk.imported += 1;
  return {
    startCalls: (context: { chat: unknown }) => {
      chunk.started.push(context.chat);
    },
    stopCalls: () => Promise.resolve(),
    callRunning: () => false,
    CallsRoot: () => <p>calls drawn</p>,
  };
});

/** The page's idle periods, run by the test. */
const idle: (() => void)[] = [];
beforeEach(() => {
  idle.length = 0;
  window.requestIdleCallback = (callback: IdleRequestCallback) => {
    idle.push(() => {
      callback({ didTimeout: false, timeRemaining: () => 50 });
    });
    return idle.length;
  };
});
afterEach(() => {
  cleanup();
  Reflect.deleteProperty(window, 'requestIdleCallback');
});

function renderGate(chat: FakeChat) {
  const root = createRootRoute({ component: () => <CallsGate>{null}</CallsGate> });
  const router = createRouter({
    routeTree: root,
    history: createMemoryHistory({ initialEntries: ['/'] }),
  });
  const Providers = providers(chat);
  return render(
    <ServicesProvider services={{} as AppServices}>
      <Providers>
        <RouterProvider router={router} />
      </Providers>
    </ServicesProvider>,
  );
}

test("the loader's level is the core's calls level", () => {
  expect(CALLS_LEVEL).toBe(CALLS_FEATURE_LEVEL);
});

/** The connection's Welcome as the loader reads it (`chat.ws.welcome`); null: not open. */
function setWelcome(chat: FakeChat, callsEnabled: boolean | null): void {
  (chat.client.ws as { welcome: unknown }).welcome =
    callsEnabled === null ? null : { featureLevel: 5, limits: { callsEnabled } };
}

/** Lets the page's idle periods run, then waits a little. */
async function idleAndWait(): Promise<void> {
  await new Promise((resolve) => setTimeout(resolve, 30));
  for (const run of idle.splice(0)) run();
  await new Promise((resolve) => setTimeout(resolve, 30));
}

test('nothing loads below level 5 or where calls are not announced; where they are, the chunk loads when idle, once', async () => {
  const chat = new FakeChat();
  chat.publish({ featureLevel: 4 });
  const view = renderGate(chat);
  await idleAndWait();
  expect(idle).toEqual([]);
  expect(chunk.imported).toBe(0);
  expect(view.container.textContent).toBe('');

  // Level 5 on a node without a media node: `callsEnabled` absent, nothing is asked for.
  setWelcome(chat, false);
  chat.publish({ featureLevel: 5, connection: 'open' });
  await idleAndWait();
  expect(idle).toEqual([]);
  expect(chunk.imported).toBe(0);
  expect(view.container.textContent).toBe('');

  // Announced (a new Welcome).
  setWelcome(chat, true);
  chat.publish({ connection: 'reconnecting' });
  chat.publish({ connection: 'open' });
  await waitFor(() => {
    expect(idle).toHaveLength(1);
  });
  // Not before the page is idle.
  expect(chunk.started).toEqual([]);
  for (const run of idle.splice(0)) run();
  await waitFor(() => {
    expect(view.container.textContent).toBe('calls drawn');
  });
  expect(chunk.imported).toBe(1);
  expect(chunk.started).toEqual([chat.client]);

  // A reconnect (no Welcome for a while), then a node that does not announce calls: the chunk stays
  // and is neither imported nor started again (its entry goes quiet by itself).
  setWelcome(chat, null);
  chat.publish({ connection: 'reconnecting' });
  await idleAndWait();
  setWelcome(chat, false);
  chat.publish({ connection: 'open' });
  await idleAndWait();
  expect(view.container.textContent).toBe('calls drawn');
  expect(chunk.imported).toBe(1);
  expect(chunk.started).toEqual([chat.client]);
});
