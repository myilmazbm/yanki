// A reload in the middle of a call (features/calls/root.tsx, m5-e2e-calls): the reloaded tab finds
// its seat held by the request of the page it replaced (another device to the entry) and takes it
// back with a join; a load that is no reload, or comes too late, a call that is over, or a seat
// nobody else holds, takes nothing; a passing failure is tried once more.
import { act, cleanup, render, waitFor } from '@testing-library/react';
import { createFakeCallsClient } from '@yanki/core/testing/calls';
import type { FakeCallsClient } from '@yanki/core/testing/calls';
import { setLocalePreference } from '@yanki/i18n/web';
import { afterEach, beforeEach, expect, test } from 'vitest';
import {
  CallsRoot,
  HERE_KEY,
  RELOAD_WINDOW_MS,
  RESUMED_KEY,
} from '../../src/features/calls/root.tsx';
import type { RingEnvironment } from '../../src/features/calls/ring/RingLayer.tsx';
import { startCalls, stopCalls } from '../../src/features/calls/session.ts';
import { registerCallWindow } from '../../src/features/calls/window.tsx';
import type { AppServices } from '../../src/platform/services.tsx';
import { FakeChat, providers } from '../timeline/chat.tsx';

const CALL = '0193a2b4-0000-7000-8000-0000000000f7';
const CONVERSATION = '0193a2b4-0000-7000-8000-0000000000c7';

const environment: RingEnvironment = {
  shell: {
    ring: () => Promise.resolve({ owner: 'page', reason: 'no-shell' }),
    end: () => undefined,
    events: () => () => undefined,
  },
  tone: { start: () => undefined, stop: () => undefined },
  show: () => null,
  policy: () => new Promise(() => undefined),
  seen: () => true,
  onSeenChange: () => () => undefined,
};

let calls: FakeCallsClient;
let chat: FakeChat;

beforeEach(() => {
  setLocalePreference('en');
  registerCallWindow(() => null);
  chat = new FakeChat();
  calls = createFakeCallsClient();
  startCalls(
    {
      chat: chat.client,
      services: {} as AppServices,
      router: { navigate: () => Promise.resolve(), subscribe: () => () => undefined },
      registerCallSlot: () => () => undefined,
    },
    () => calls,
  );
});

afterEach(async () => {
  cleanup();
  await stopCalls(false, false);
  window.sessionStorage.clear();
});

function renderRoot(): void {
  const Providers = providers(chat);
  render(
    <Providers>
      <CallsRoot environment={environment} />
    </Providers>,
  );
}

const methods = (): string[] => calls.requests.map((request) => request.method);

/** The page of this tab went `ago` ms before this load, in `CALL` (what the call window writes). */
function leftAgo(ago = 2_000): void {
  window.sessionStorage.setItem(
    HERE_KEY,
    JSON.stringify({ id: CALL, at: Date.now() - ago, mic: false }),
  );
}

/** This page load's own navigation type (jsdom has no navigation entry). */
function loadedBy(type: NavigationTimingType): void {
  Object.defineProperty(performance, 'getEntriesByType', {
    configurable: true,
    value: (kind: string) => (kind === 'navigation' ? [{ type }] : []),
  });
}

afterEach(() => {
  Reflect.deleteProperty(performance, 'getEntriesByType');
});

/** No request goes out for a while (the effect's read would be the first). */
async function nothingAsked(): Promise<void> {
  await act(() => new Promise((resolve) => setTimeout(resolve, 50)));
  expect(methods()).toEqual([]);
}

test('a tab reloaded in a call takes its seat back from the page it replaced', async () => {
  leftAgo();
  loadedBy('reload');
  // The seat is held by the request of the page before the reload: another device to the entry.
  calls.live({ id: CALL, conversationId: CONVERSATION, me: 'joined', elsewhere: true });
  renderRoot();
  await waitFor(() => {
    expect(methods()).toEqual(['read', 'join']);
  });
  expect(calls.getState().current?.call.id).toBe(CALL);
  // The window joins it at once (room/CallRoom.tsx), with the microphone as the page left it: the
  // key the page wrote is handed to the window as it was; it is the window's to write again.
  expect(JSON.parse(window.sessionStorage.getItem(RESUMED_KEY) ?? '{}')).toMatchObject({
    id: CALL,
    mic: false,
  });
  expect(window.sessionStorage.getItem(HERE_KEY)).toBeNull();
});

test('a take-back cut short by another reload leaves nothing for a later join of the call', async () => {
  // The page before this one was joining (`RESUMED_KEY` written, its window not yet open).
  window.sessionStorage.setItem(
    RESUMED_KEY,
    JSON.stringify({ id: CALL, at: Date.now(), joined: true, mic: true }),
  );
  loadedBy('reload');
  renderRoot();
  await nothingAsked();
  expect(window.sessionStorage.getItem(RESUMED_KEY)).toBeNull();
});

test.each([
  ['a new load (a duplicated tab)', 'navigate', 2_000],
  ['a restored or back load', 'back_forward', 2_000],
  ['a reload long after the page went', 'reload', RELOAD_WINDOW_MS + 1_000],
] as const)('%s takes nothing back', async (_, type, ago) => {
  leftAgo(ago);
  loadedBy(type);
  calls.live({ id: CALL, conversationId: CONVERSATION, me: 'joined', elsewhere: true });
  renderRoot();
  await nothingAsked();
  expect(window.sessionStorage.getItem(HERE_KEY)).toBeNull();
});

test.each([
  ['a call that is over meanwhile', { state: 'ended', canJoin: false }],
  ['a seat no other device holds', { me: 'joined', elsewhere: false }],
  ['a call the person cannot join', { me: 'joined', elsewhere: true, canJoin: false }],
] as const)('%s is not joined', async (_, call) => {
  leftAgo();
  loadedBy('reload');
  calls.live({ id: CALL, conversationId: CONVERSATION, ...call });
  renderRoot();
  await waitFor(() => {
    expect(methods()).toEqual(['read']);
  });
  await act(() => Promise.resolve());
  expect(methods()).toEqual(['read']);
  expect(window.sessionStorage.getItem(HERE_KEY)).toBeNull();
  expect(window.sessionStorage.getItem(RESUMED_KEY)).toBeNull();
});

test('a read that fails for a passing reason is tried once more, and the seat taken back', async () => {
  leftAgo();
  loadedBy('reload');
  calls.live({ id: CALL, conversationId: CONVERSATION, me: 'joined', elsewhere: true });
  calls.refuseNext('read', 'network');
  renderRoot();
  await waitFor(
    () => {
      expect(methods()).toEqual(['read', 'read', 'join']);
    },
    { timeout: 3_000 },
  );
  expect(calls.getState().current?.call.id).toBe(CALL);
});

test('a read that fails twice keeps the key for a later reload, and joins nothing', async () => {
  leftAgo();
  loadedBy('reload');
  calls.live({ id: CALL, conversationId: CONVERSATION, me: 'joined', elsewhere: true });
  calls.refuseNext('read', 'failed');
  renderRoot();
  await waitFor(() => {
    expect(methods()).toEqual(['read']);
  });
  calls.refuseNext('read', 'failed');
  await waitFor(
    () => {
      expect(methods()).toEqual(['read', 'read']);
    },
    { timeout: 3_000 },
  );
  await act(() => new Promise((resolve) => setTimeout(resolve, 50)));
  expect(methods()).toEqual(['read', 'read']);
  expect(window.sessionStorage.getItem(HERE_KEY)).not.toBeNull();
});

test('a join refused for good leaves nothing behind', async () => {
  leftAgo();
  loadedBy('reload');
  calls.live({ id: CALL, conversationId: CONVERSATION, me: 'joined', elsewhere: true });
  calls.refuseNext('join', 'full');
  renderRoot();
  await waitFor(() => {
    expect(methods()).toEqual(['read', 'join']);
  });
  await act(() => Promise.resolve());
  expect(calls.getState().current).toBeNull();
  expect(window.sessionStorage.getItem(HERE_KEY)).toBeNull();
  expect(window.sessionStorage.getItem(RESUMED_KEY)).toBeNull();
});
