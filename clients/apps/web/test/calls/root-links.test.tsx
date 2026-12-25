// The calls root and a meeting's link (features/calls/root.tsx): the links' chunk is loaded only
// once calls are available, and then opens the link waiting in the tab and the ones left later; a
// chunk that could not be loaded is tried again when the next link is left.
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import { createFakeCallsClient } from '@yanki/core/testing/calls';
import type { FakeCallsClient } from '@yanki/core/testing/calls';
import { setLocalePreference } from '@yanki/i18n/web';
import { afterEach, beforeAll, beforeEach, expect, test, vi } from 'vitest';
import { CallsRoot } from '../../src/features/calls/root.tsx';
import type { RingEnvironment } from '../../src/features/calls/ring/RingLayer.tsx';
import { startCalls, stopCalls } from '../../src/features/calls/session.ts';
import { registerCallWindow } from '../../src/features/calls/window.tsx';
import { leaveMeetingLink, MEETING_LINK_KEY } from '../../src/platform/meetingLink.ts';
import type { AppServices } from '../../src/platform/services.tsx';
import { FakeChat, providers } from '../timeline/chat.tsx';

const CALL = '0193a2b4-0000-7000-8000-0000000000f1';
const SECRET = 'q2V0LXNlY3JldC1vZi1hLXRlc3QtbWVldGluZy1saW5rLTA';

/** `fail` makes the next import of the links' chunk fail (a network blip). */
const chunk = vi.hoisted(() => ({ fail: false }));
vi.mock('../../src/features/calls/meeting/link/link.tsx', async (original) => {
  if (chunk.fail) {
    chunk.fail = false;
    throw new Error('offline');
  }
  return original();
});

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

beforeAll(async () => {
  // The links' chunk is transformed (with the React Compiler) on first import, which on a slow
  // runner can take longer than the dialog's wait. The real module is loaded here first (not the
  // mock, whose failure the first test controls), so the waits below are for the root's behaviour.
  await vi.importActual('../../src/features/calls/meeting/link/link.tsx');
});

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

const joins = (): unknown[] => calls.requests.filter((r) => r.method === 'join').map((r) => r.args);

test('a chunk that did not load is tried again with the next link, which then opens', async () => {
  chunk.fail = true;
  renderRoot();
  await waitFor(() => {
    expect(chunk.fail).toBe(false);
  });
  await act(() => Promise.resolve());
  act(() => {
    leaveMeetingLink('/meet');
  });
  expect(await screen.findByRole('dialog', { name: 'New meeting' })).toBeTruthy();
  expect(window.sessionStorage.getItem(MEETING_LINK_KEY)).toBeNull();
});

test('no links chunk while calls are not available; once they are, a waiting link opens', async () => {
  calls.setAvailable(false);
  window.sessionStorage.setItem(MEETING_LINK_KEY, `/meet/${CALL}#${SECRET}`);
  renderRoot();
  // Loaded, the chunk would take the link at once.
  await act(() => new Promise((resolve) => setTimeout(resolve, 50)));
  expect(window.sessionStorage.getItem(MEETING_LINK_KEY)).not.toBeNull();
  expect(joins()).toEqual([]);
  act(() => {
    calls.setAvailable(true);
  });
  await waitFor(() => {
    expect(joins()).toEqual([[CALL, { secret: SECRET }]]);
  });
  expect(window.sessionStorage.getItem(MEETING_LINK_KEY)).toBeNull();
});
