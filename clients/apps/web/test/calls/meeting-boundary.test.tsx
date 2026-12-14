// The meeting views' chunk failing to load (features/calls/room/CallRoom.tsx): the call window
// keeps the call, its media session and its controls, and says the views could not be loaded; the
// call's media is not let go (a view-only chunk never takes the call down with it).
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import { createFakeCallsClient } from '@yanki/core/testing/calls';
import type { FakeCallsClient } from '@yanki/core/testing/calls';
import type { CallMediaPort } from '@yanki/core/calls';
import { setLocalePreference } from '@yanki/i18n/web';
import { useSyncExternalStore } from 'react';
import { afterEach, beforeAll, beforeEach, expect, test, vi } from 'vitest';
import { CallWindowFrame } from '../../src/features/calls/room/frame.tsx';
import type { CallMediaOptions } from '../../src/features/calls/room/callMedia.ts';
import { DEVICE_PREFS_KEY } from '../../src/features/calls/room/devices.ts';
import {
  CallWindowHost,
  openCallWindow,
  registerCallWindow,
} from '../../src/features/calls/window.tsx';
import { setChunkProbe } from '../../src/shell/chunks.ts';
import { FakeChat, OTHER, providers, SELF } from '../timeline/chat.tsx';
import { FakeLibrary } from './fakeMedia.ts';

const shared = vi.hoisted(() => ({ library: { current: null as FakeLibrary | null } }));

vi.mock('../../src/features/calls/room/media.ts', async () => {
  const { createCallMediaSession } = await import('../../src/features/calls/room/callMedia.ts');
  return {
    createCallMedia: (options: Omit<CallMediaOptions, 'library'>) => {
      const library = shared.library.current;
      if (library === null) throw new Error('no fake library');
      return createCallMediaSession({ ...options, library });
    },
  };
});

vi.mock('../../src/platform/desktopCall.ts', () => ({
  desktopShell: () => null,
  desktopSetInCall: () => undefined,
  onDesktopCall: () => () => undefined,
}));

// The views' chunk is gone (the browser's own words for a failed import).
vi.mock('../../src/features/calls/meeting/Meeting.tsx', () => ({
  get MeetingRoom(): never {
    throw new Error(
      'Failed to fetch dynamically imported module: https://yanki.corp.example/assets/Meeting-x.js',
    );
  },
}));

const CALL = '0193a2b4-0000-7000-8000-0000000000f1';

let calls: FakeCallsClient;
let library: FakeLibrary;
let undo: () => void = () => undefined;

function Host() {
  const state = useSyncExternalStore(
    (listener) => calls.subscribe(listener),
    () => calls.getState(),
  );
  return <CallWindowHost calls={calls} current={state.current} />;
}

beforeAll(async () => {
  await import('../../src/features/calls/room/CallRoom.tsx');
}, 30_000);

beforeEach(() => {
  setLocalePreference('en');
  registerCallWindow(CallWindowFrame);
  calls = createFakeCallsClient();
  library = new FakeLibrary();
  shared.library.current = library;
  // A failed import is the network's (the server still serves this version).
  undo = setChunkProbe({
    online: () => true,
    currentEntry: () => '/assets/index-a.js',
    serverEntry: () => Promise.resolve('/assets/index-a.js'),
    partGone: () => Promise.resolve(false),
  });
  // React reports caught render errors on the console; the test looks at the screen.
  vi.spyOn(console, 'error').mockImplementation(() => undefined);
});

afterEach(() => {
  cleanup();
  undo();
  vi.restoreAllMocks();
  window.localStorage.clear();
});

test('the views cannot be loaded: the call, its media and its controls stay', async () => {
  window.localStorage.setItem(DEVICE_PREFS_KEY, JSON.stringify({ check: false }));
  const chat = new FakeChat();
  chat.directory.remember([{ id: OTHER, displayName: 'Ayşe Yılmaz', active: true }]);
  const Providers = providers(chat);
  let first: CallMediaPort | null = null;
  const attach = calls.attachMedia.bind(calls);
  calls.attachMedia = (port) => {
    first ??= port;
    return attach(port);
  };
  render(
    <Providers>
      <Host />
    </Providers>,
  );
  await act(async () => {
    await Promise.resolve();
    const view = calls.enter(
      CALL,
      { kind: 'meeting', startedBy: SELF, role: 'host', canEnd: true, title: 'Weekly' },
      { via: 'meeting' },
    );
    openCallWindow(view);
  });
  await waitFor(
    () => {
      expect(calls.port).not.toBeNull();
    },
    { timeout: 10_000 },
  );
  act(() => {
    first?.connect({ url: 'wss://yanki.corp.example/media/n1', token: 'test-media-token' });
    library.room.joined();
    library.room.addRemote(OTHER);
  });
  // The boundary's note, with the small call's tiles and the controls kept.
  expect(await screen.findByRole('button', { name: 'Try again' })).toBeTruthy();
  expect(screen.getByRole('button', { name: 'Leave' })).toBeTruthy();
  expect(screen.getByRole('button', { name: 'Microphone' })).toBeTruthy();
  expect(document.querySelector(`[data-call-tile="${OTHER}"]`)).not.toBeNull();
  // The call's media was not let go.
  expect(calls.port).toBe(first);
  expect(library.room.disconnects).toEqual([]);
});
