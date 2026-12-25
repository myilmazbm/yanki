// The note of a seat lost with the connection while the call goes on (features/calls/dropped):
// the sentence and "join again" in the window's place, the refusal of a join, the microphone kept
// off for the window that joins next, and the ordinary note once the call ended meanwhile.
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createFakeCallsClient } from '@yanki/core/testing/calls';
import type { FakeCallsClient } from '@yanki/core/testing/calls';
import { setLocalePreference } from '@yanki/i18n/web';
import { afterEach, beforeEach, expect, test } from 'vitest';
import { PREFS_KEY, REJOIN_KEY } from '../../src/features/calls/dropped/DroppedNote.tsx';
import type { RingEnvironment } from '../../src/features/calls/ring/RingLayer.tsx';
import { DEVICE_PREFS_KEY } from '../../src/features/calls/room/devices.ts';
import { outText } from '../../src/features/calls/room/frame.tsx';
import { CallsRoot, RESUMED_KEY } from '../../src/features/calls/root.tsx';
import { startCalls, stopCalls } from '../../src/features/calls/session.ts';
import { registerCallWindow } from '../../src/features/calls/window.tsx';
import type { AppServices } from '../../src/platform/services.tsx';
import { FakeChat, providers } from '../timeline/chat.tsx';

const CALL = '0193a2b4-0000-7000-8000-0000000000f8';
const LOST = 'You left the call because your connection was lost; the call goes on.';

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

beforeEach(async () => {
  setLocalePreference('en');
  registerCallWindow(({ current }) => (
    <p>window {current.out === undefined ? 'in' : outText(current.out)}</p>
  ));
  const chat = new FakeChat();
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
  const Providers = providers(chat);
  render(
    <Providers>
      <CallsRoot environment={environment} />
    </Providers>,
  );
  act(() => {
    calls.enter(CALL, { kind: 'meeting', title: 'Weekly plan' });
  });
  await screen.findByText('window in');
});

afterEach(async () => {
  cleanup();
  await stopCalls(false, false);
  window.sessionStorage.clear();
  window.localStorage.clear();
});

test('the lost connection is said with the way back, which opens the window again', async () => {
  act(() => {
    calls.out('dropped');
  });
  expect(await screen.findByText(LOST)).toBeDefined();
  expect(screen.getByText('Weekly plan')).toBeDefined();
  calls.refuseNext('join', 'full');
  await userEvent.click(screen.getByRole('button', { name: 'Join again' }));
  expect(await screen.findByText(/The call is full/)).toBeDefined();
  await userEvent.click(screen.getByRole('button', { name: 'Join again' }));
  expect(await screen.findByText('window in')).toBeDefined();
  expect(screen.queryByRole('button', { name: 'Join again' })).toBeNull();
});

test.each([
  ['the check is shown', '{}', false],
  ['the person turned the check off: joined at once', '{"check":false}', true],
])('the window that joins next opens with the microphone off; %s', async (_, prefs, joined) => {
  // The names written out in the note's chunk.
  expect([REJOIN_KEY, PREFS_KEY]).toEqual([RESUMED_KEY, DEVICE_PREFS_KEY]);
  window.localStorage.setItem(DEVICE_PREFS_KEY, prefs);
  act(() => {
    calls.out('dropped');
  });
  await screen.findByText(LOST);
  await waitFor(() => {
    expect(JSON.parse(window.sessionStorage.getItem(RESUMED_KEY) ?? 'null')).toEqual({
      id: CALL,
      joined,
      mic: false,
    });
  });
});

test('the call ended while the note stood: the window’s ordinary note says so', async () => {
  act(() => {
    calls.out('dropped');
  });
  await screen.findByText(LOST);
  act(() => {
    calls.out('ended');
  });
  expect(await screen.findByText('window outEnded')).toBeDefined();
  expect(screen.queryByText(LOST)).toBeNull();
});
