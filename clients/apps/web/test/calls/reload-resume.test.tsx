// A reload in the middle of a call (features/calls/root.tsx, m5-e2e-calls): the reloaded tab finds
// its seat held by the request of the page it replaced (another device to the entry) and takes it
// back with a join; a call that is over, or a tab that was not in it, takes nothing.
import { act, cleanup, render, waitFor } from '@testing-library/react';
import { createFakeCallsClient } from '@yanki/core/testing/calls';
import type { FakeCallsClient } from '@yanki/core/testing/calls';
import { setLocalePreference } from '@yanki/i18n/web';
import { afterEach, beforeEach, expect, test } from 'vitest';
import { CallsRoot, HERE_KEY, RESUMED_KEY } from '../../src/features/calls/root.tsx';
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
      router: { navigate: () => Promise.resolve() },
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

test('a tab reloaded in a call takes its seat back from the page it replaced', async () => {
  window.sessionStorage.setItem(HERE_KEY, CALL);
  // The seat is held by the request of the page before the reload: another device to the entry.
  calls.live({ id: CALL, conversationId: CONVERSATION, me: 'joined', elsewhere: true });
  renderRoot();
  await waitFor(() => {
    expect(methods()).toEqual(['read', 'join']);
  });
  expect(calls.getState().current?.call.id).toBe(CALL);
  // The window joins it at once (room/CallRoom.tsx); the key is the window's to write again.
  expect(window.sessionStorage.getItem(RESUMED_KEY)).toBe(CALL);
  expect(window.sessionStorage.getItem(HERE_KEY)).toBeNull();
});

test('a call that is over meanwhile is not joined', async () => {
  window.sessionStorage.setItem(HERE_KEY, CALL);
  calls.live({ id: CALL, conversationId: CONVERSATION, state: 'ended', canJoin: false });
  renderRoot();
  await waitFor(() => {
    expect(methods()).toEqual(['read']);
  });
  await act(() => Promise.resolve());
  expect(methods()).toEqual(['read']);
  expect(window.sessionStorage.getItem(HERE_KEY)).toBeNull();
  expect(window.sessionStorage.getItem(RESUMED_KEY)).toBeNull();
});
