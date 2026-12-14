// The calls' loader in the first load (features/calls/loader.tsx): below feature level 5 the calls
// chunk is never imported and nothing is drawn; at level 5 it is imported once the page is idle and
// the entry is created for the running client.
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

test('below level 5 nothing loads and nothing is drawn; at level 5 the chunk loads when idle', async () => {
  const chat = new FakeChat();
  chat.publish({ featureLevel: 4 });
  const view = renderGate(chat);
  await new Promise((resolve) => setTimeout(resolve, 30));
  for (const run of idle.splice(0)) run();
  await new Promise((resolve) => setTimeout(resolve, 30));
  expect(idle).toEqual([]);
  expect(chunk.imported).toBe(0);
  expect(view.container.textContent).toBe('');

  chat.publish({ featureLevel: 5 });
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
});
