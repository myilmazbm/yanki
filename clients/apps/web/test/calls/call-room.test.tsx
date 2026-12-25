// The call window on the screen (features/calls/room), with the media library faked behind its
// wrapper and the desktop shell's bridge faked: the shell told on join and leave and its "leave"
// obeyed; the check, Join, the toggles under a host's mute; a refused device in a sentence;
// minimised and restored; Leave releasing every device; why the device is out, said; a call that
// rang joining at once whatever its devices do; the length counted without the wall clock.
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createFakeCallsClient } from '@yanki/core/testing/calls';
import type { FakeCallsClient } from '@yanki/core/testing/calls';
import type { ClientErrorReport } from '@yanki/core';
import type { CallEntry, CallMediaPort } from '@yanki/core/calls';
import { setLocalePreference } from '@yanki/i18n/web';
import { StrictMode, useSyncExternalStore } from 'react';
import { afterEach, beforeAll, beforeEach, describe, expect, test, vi } from 'vitest';
import { ErrorReporter } from '../../src/data/reporter.ts';
import { CallWindowFrame } from '../../src/features/calls/room/frame.tsx';
import type { CallMediaOptions } from '../../src/features/calls/room/callMedia.ts';
import { DEVICE_PREFS_KEY } from '../../src/features/calls/room/devices.ts';
import {
  CallWindowHost,
  openCallWindow,
  registerCallWindow,
} from '../../src/features/calls/window.tsx';
import type { DesktopCallEvent } from '../../src/platform/desktopCall.ts';
import { CONVERSATION, FakeChat, OTHER, providers, SELF } from '../timeline/chat.tsx';
import { FakeLibrary } from './fakeMedia.ts';

const shared = vi.hoisted(() => ({
  library: { current: null as FakeLibrary | null },
  inCall: [] as (string | null)[],
  shell: new Set<(event: DesktopCallEvent) => void>(),
}));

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
  desktopSetInCall: (id: string | null) => {
    shared.inCall.push(id);
  },
  onDesktopCall: (listener: (event: DesktopCallEvent) => void) => {
    shared.shell.add(listener);
    return () => {
      shared.shell.delete(listener);
    };
  },
}));

const CALL = '0193a2b4-0000-7000-8000-0000000000e1';
const TOKEN = 'test-media-token';

let calls: FakeCallsClient;
let chat: FakeChat;
let library: FakeLibrary;
/** The application's own error reporter; what it sends. */
let reporter: ErrorReporter;
let reports: ClientErrorReport[];

function Host() {
  const state = useSyncExternalStore(
    (listener) => calls.subscribe(listener),
    () => calls.getState(),
  );
  return (
    <CallWindowHost
      calls={calls}
      current={state.current}
      report={(error, context) => {
        reporter.report(error, 'error', 'operation_failed', context);
      }}
    />
  );
}

/** The browser's devices and permissions, which a test changes (`changed` tells the page). */
function fakeBrowser(
  devices: Partial<MediaDeviceInfo>[],
  permissions: Record<string, PermissionState>,
) {
  const listeners = new Set<() => void>();
  const browser = {
    devices,
    permissions,
    changed: () =>
      act(async () => {
        for (const listener of listeners) listener();
        await new Promise((resolve) => setTimeout(resolve, 0));
      }),
    restore: () => {
      Reflect.deleteProperty(navigator, 'mediaDevices');
      Reflect.deleteProperty(navigator, 'permissions');
    },
  };
  Object.defineProperty(navigator, 'mediaDevices', {
    configurable: true,
    value: {
      enumerateDevices: () => Promise.resolve(browser.devices),
      addEventListener: (_: string, listener: () => void) => listeners.add(listener),
      removeEventListener: (_: string, listener: () => void) => listeners.delete(listener),
    },
  });
  Object.defineProperty(navigator, 'permissions', {
    configurable: true,
    value: {
      query: ({ name }: { readonly name: string }) =>
        Promise.resolve({ state: browser.permissions[name] }),
    },
  });
  return browser;
}

async function openCall(
  options: {
    readonly strict?: boolean;
    readonly open?: boolean;
    readonly id?: string;
    /** How the seat was taken (a join from the band unless said). */
    readonly via?: CallEntry;
    readonly beganAt?: number;
    /** Who started it (the caller by default is another person: this device answered). */
    readonly startedBy?: string;
    readonly startedByMe?: boolean;
  } = {},
): Promise<void> {
  const Providers = providers(chat);
  // The entry hands its pair to the port attached first (it has nothing for a later one).
  let first: CallMediaPort | null = null;
  const attach = calls.attachMedia.bind(calls);
  calls.attachMedia = (port) => {
    first ??= port;
    return attach(port);
  };
  const tree = (
    <Providers>
      <Host />
    </Providers>
  );
  render(options.strict === true ? <StrictMode>{tree}</StrictMode> : tree);
  await act(async () => {
    await Promise.resolve();
    const view = calls.enter(
      options.id ?? CALL,
      {
        conversationId: CONVERSATION,
        canEnd: true,
        ...(options.startedBy === undefined ? {} : { startedBy: options.startedBy }),
        ...(options.startedByMe === undefined ? {} : { startedByMe: options.startedByMe }),
      },
      {
        ...(options.via === undefined ? {} : { via: options.via }),
        ...(options.beganAt === undefined ? {} : { beganAt: options.beganAt }),
      },
    );
    if (options.open !== false) openCallWindow(view);
  });
  // The window's chunk loads first (a cold import in the test runner can take a second or two).
  await waitFor(
    () => {
      expect(calls.port).not.toBeNull();
    },
    { timeout: 10_000 },
  );
  act(() => {
    first?.connect({ url: 'wss://yanki.corp.example/media/n1', token: TOKEN });
    library.room.joined();
  });
}

// The window's chunk is imported once before the tests (a cold import takes seconds here).
beforeAll(async () => {
  await import('../../src/features/calls/room/CallRoom.tsx');
}, 30_000);

beforeEach(() => {
  setLocalePreference('en');
  registerCallWindow(CallWindowFrame);
  chat = new FakeChat();
  chat.directory.remember([
    { id: OTHER, displayName: 'Ayşe Yılmaz', active: true },
    { id: SELF, displayName: 'Test User', active: true },
  ]);
  calls = createFakeCallsClient();
  library = new FakeLibrary();
  shared.library.current = library;
  shared.inCall = [];
  reports = [];
  reporter = new ErrorReporter({
    send: (report) => {
      reports.push(report);
      return Promise.resolve();
    },
    appVersion: '1.0.0',
    platform: 'web',
    origin: 'https://yanki.corp.example',
  });
});

afterEach(() => {
  cleanup();
  window.localStorage.clear();
  window.sessionStorage.clear();
});

describe('the call window', () => {
  test('the shell is told on join and leave, and its "leave" is obeyed', async () => {
    await openCall();
    expect(shared.inCall).toEqual([CALL]);
    await screen.findByRole('button', { name: 'Join' });
    act(() => {
      for (const listener of shared.shell) listener({ callId: CALL, action: 'leave' });
    });
    expect(calls.requests.map((r) => r.method)).toContain('leave');
    await waitFor(() => {
      expect(shared.inCall).toEqual([CALL, null]);
    });
  });

  test('the check, then Join: published and heard; a host mute shows off and is undone by the person', async () => {
    await openCall();
    const join = await screen.findByRole('button', { name: 'Join' });
    // The window opened by the person has the focus.
    await waitFor(() => {
      expect(document.activeElement?.closest('[data-call-window]')).not.toBeNull();
    });
    await userEvent.click(join);
    const room = library.room;
    expect(room.localParticipant.published.map(([, s]) => s)).toEqual(['microphone']);
    act(() => {
      room.addRemote(OTHER);
    });
    expect(await screen.findByRole('group', { name: 'Ayşe Yılmaz' })).toBeTruthy();
    const mic = screen.getByRole('button', { name: 'Microphone' });
    expect(mic.getAttribute('aria-pressed')).toBe('true');
    act(() => {
      void library.tracks[0]?.mute(); // the host's mute
    });
    expect(mic.getAttribute('aria-pressed')).toBe('false');
    await userEvent.click(mic);
    expect(screen.getByRole('button', { name: 'Microphone' }).getAttribute('aria-pressed')).toBe(
      'true',
    );
  });

  test('mounted twice (strict mode), the window keeps the one session the pair went to', async () => {
    await openCall({ strict: true });
    await userEvent.click(await screen.findByRole('button', { name: 'Join' }));
    expect(library.rooms).toHaveLength(1);
    expect(library.room.localParticipant.published.map(([, s]) => s)).toEqual(['microphone']);
    expect(library.tracks.filter((t) => !t.stopped)).toHaveLength(1);
  });

  test('a call the person did not open waits with the check, not minimised', async () => {
    // A call id `openCallWindow` never named in this file.
    await openCall({ open: false, id: '0193a2b4-0000-7000-8000-0000000000e2' });
    expect(await screen.findByRole('button', { name: 'Join' })).toBeTruthy();
    expect(document.querySelector('[data-call-window="minimised"]')).toBeNull();
  });

  test('dropped by the server while the entry asks where the call is: "Reconnecting", steadily', async () => {
    window.localStorage.setItem(DEVICE_PREFS_KEY, JSON.stringify({ check: false }));
    await openCall();
    await screen.findByRole('button', { name: 'Leave' });
    act(() => {
      library.room.emit('disconnected', 4);
    });
    expect(calls.signals).toEqual(['gone']);
    act(() => {
      calls.setLocating(true);
    });
    act(() => {
      calls.setLocating(false);
    });
    expect(screen.getByRole('status').textContent).toBe('Reconnecting…');
  });

  test('without the check the call is joined at once', async () => {
    window.localStorage.setItem(DEVICE_PREFS_KEY, JSON.stringify({ check: false }));
    await openCall();
    await screen.findByRole('button', { name: 'Leave' });
    expect(screen.queryByRole('button', { name: 'Join' })).toBeNull();
    await waitFor(() => {
      expect(library.room.localParticipant.published.length).toBe(1);
    });
  });

  test('an answered call joins at once: microphone on, camera off, no check', async () => {
    // The remembered switch and camera do not hold a call that rang (P40 c).
    window.localStorage.setItem(DEVICE_PREFS_KEY, JSON.stringify({ check: true, cameraOn: true }));
    await openCall({ via: 'answer' });
    await screen.findByRole('button', { name: 'Leave' });
    expect(screen.queryByRole('button', { name: 'Join' })).toBeNull();
    await waitFor(() => {
      expect(library.room.localParticipant.published.map(([, s]) => s)).toEqual(['microphone']);
    });
    expect(library.tracks).toHaveLength(1);
    expect(screen.getByRole('button', { name: 'Camera' }).getAttribute('aria-pressed')).toBe(
      'false',
    );
  });

  test('a page that goes in a call leaves the call in the tab; a call taken back after a reload joins at once', async () => {
    window.sessionStorage.setItem(
      'yanki.call.resumed',
      JSON.stringify({ id: CALL, at: Date.now(), joined: true, mic: true }),
    );
    // A join from the band (the check, by default) that the reloaded tab made to take its seat back.
    await openCall();
    await screen.findByRole('button', { name: 'Leave' });
    expect(screen.queryByRole('button', { name: 'Join' })).toBeNull();
    expect(window.sessionStorage.getItem('yanki.call.resumed')).toBeNull();
    // The microphone as the page left it (on), the camera off.
    await waitFor(() => {
      expect(library.room.localParticipant.published.map(([, s]) => s)).toEqual(['microphone']);
    });
    // Nothing is kept while the page stays (a duplicated tab copies nothing to take back) ...
    expect(window.sessionStorage.getItem('yanki.call.here')).toBeNull();
    // ... and the call, the moment and the microphone when it goes.
    window.dispatchEvent(new Event('pagehide'));
    const kept = JSON.parse(window.sessionStorage.getItem('yanki.call.here') ?? '{}') as {
      id?: string;
      at?: number;
      joined?: boolean;
      mic?: boolean;
    };
    expect(kept.id).toBe(CALL);
    expect(kept.joined).toBe(true);
    expect(kept.mic).toBe(true);
    expect(Math.abs(Date.now() - (kept.at ?? 0))).toBeLessThan(5_000);
    await act(async () => {
      await calls.leave(CALL);
    });
    expect(window.sessionStorage.getItem('yanki.call.here')).toBeNull();
  });

  test.each([
    ['off', { mic: false }],
    ['not said', {}],
  ])(
    'a call taken back after a reload whose microphone was %s comes back with nothing captured (never more open)',
    async (_, mic) => {
      window.sessionStorage.setItem(
        'yanki.call.resumed',
        JSON.stringify({ id: CALL, at: Date.now(), joined: true, ...mic }),
      );
      await openCall();
      const microphone = await screen.findByRole('button', { name: 'Microphone' });
      expect(microphone.getAttribute('aria-pressed')).toBe('false');
      await act(() => new Promise((resolve) => setTimeout(resolve, 20)));
      expect(library.tracks).toHaveLength(0);
      expect(library.room.localParticipant.published).toEqual([]);
      // The person turns it on: captured and published then.
      await userEvent.click(microphone);
      await waitFor(() => {
        expect(library.room.localParticipant.published.map(([, s]) => s)).toEqual(['microphone']);
      });
      // Gone with the microphone muted: the key says so.
      await userEvent.click(microphone);
      window.dispatchEvent(new Event('beforeunload'));
      window.dispatchEvent(new Event('pagehide'));
      const kept = JSON.parse(window.sessionStorage.getItem('yanki.call.here') ?? '{}') as {
        mic?: boolean;
      };
      expect(kept.mic).toBe(false);
    },
  );

  /** The page goes; what it left is handed to the next page (`root.tsx`), whose window opens. */
  async function reload(): Promise<void> {
    window.dispatchEvent(new Event('beforeunload'));
    window.dispatchEvent(new Event('pagehide'));
    const left = window.sessionStorage.getItem('yanki.call.here');
    if (left === null) throw new Error('nothing left');
    cleanup();
    calls = createFakeCallsClient();
    library = new FakeLibrary();
    shared.library.current = library;
    window.sessionStorage.setItem('yanki.call.resumed', left);
    await openCall();
  }

  test('a page reloaded on the check shows the check again, every time; nothing is published before Join', async () => {
    await openCall();
    await userEvent.click(await screen.findByRole('switch'));
    // The switch ("show the check") is off now, and the check still waits after the reload.
    await reload();
    const join = await screen.findByRole('button', { name: 'Join' });
    await waitFor(() => {
      expect(library.tracks).toHaveLength(1);
    });
    expect(library.room.localParticipant.published).toEqual([]);
    // The microphone switched off on the check: off after the next reload, and after Join.
    await userEvent.click(screen.getByRole('button', { name: 'Microphone' }));
    expect(join.isConnected).toBe(true);
    await reload();
    await userEvent.click(await screen.findByRole('button', { name: 'Join' }));
    await act(() => new Promise((resolve) => setTimeout(resolve, 20)));
    expect(library.tracks).toHaveLength(0);
    expect(library.room.localParticipant.published).toEqual([]);
    // Joined now: the next reload returns to the call at once, still with the microphone off.
    await reload();
    await screen.findByRole('button', { name: 'Leave' });
    expect(screen.queryByRole('button', { name: 'Join' })).toBeNull();
    expect(library.tracks).toHaveLength(0);
  });

  test("an older page's key, which does not say whether the person had joined, shows the check", async () => {
    window.sessionStorage.setItem(
      'yanki.call.resumed',
      JSON.stringify({ id: CALL, at: Date.now(), mic: true }),
    );
    await openCall();
    await screen.findByRole('button', { name: 'Join' });
    expect(library.room.localParticipant.published).toEqual([]);
  });

  test('a page that was about to go and stayed leaves the microphone as it is when it goes', async () => {
    await openCall({ via: 'answer' });
    const microphone = await screen.findByRole('button', { name: 'Microphone' });
    await waitFor(() => {
      expect(microphone.getAttribute('aria-pressed')).toBe('true');
    });
    // A link the browser hands to another program: `beforeunload`, and the page stays.
    window.dispatchEvent(new Event('beforeunload'));
    await userEvent.click(microphone);
    window.dispatchEvent(new Event('beforeunload'));
    window.dispatchEvent(new Event('pagehide'));
    expect(JSON.parse(window.sessionStorage.getItem('yanki.call.here') ?? '{}')).toMatchObject({
      joined: true,
      mic: false,
    });
  });

  test("a 1:1 call: the other person's connection drops, said in words, gone when they are back", async () => {
    window.localStorage.setItem(DEVICE_PREFS_KEY, JSON.stringify({ check: false }));
    // The caller, waiting for the other person's media: nothing dropped yet.
    await openCall({ startedByMe: true });
    await screen.findByRole('button', { name: 'Leave' });
    expect(document.querySelector('[data-call-dropped]')).toBeNull();
    expect(screen.getByText('Waiting for the others…')).toBeTruthy();
    act(() => {
      library.room.addRemote(OTHER);
    });
    expect(document.querySelector('[data-call-dropped]')).toBeNull();
    act(() => {
      library.room.remoteParticipants.delete(OTHER);
      library.room.emit('participantDisconnected');
    });
    const note = document.querySelector('[data-call-dropped]');
    expect(note?.getAttribute('role')).toBe('status');
    expect(note?.textContent).toMatch(
      /connection dropped; waiting for them to come back\. You can hang up\./,
    );
    expect(screen.queryByText('Waiting for the others…')).toBeNull();
    act(() => {
      library.room.addRemote(OTHER);
    });
    expect(document.querySelector('[data-call-dropped]')).toBeNull();
  });

  test("a 1:1 call answered after the caller's connection went: said at once that the caller's connection dropped", async () => {
    window.localStorage.setItem(DEVICE_PREFS_KEY, JSON.stringify({ check: false }));
    await openCall({ via: 'answer', startedBy: OTHER });
    await screen.findByRole('button', { name: 'Leave' });
    await waitFor(() => {
      expect(document.querySelector('[data-call-dropped]')?.textContent).toMatch(
        /^Ayşe Yılmaz's connection dropped/,
      );
    });
    expect(screen.queryByText('Waiting for the others…')).toBeNull();
    act(() => {
      library.room.addRemote(OTHER);
    });
    expect(document.querySelector('[data-call-dropped]')).toBeNull();
  });

  test('answered with no microphone at all: said, and in the call', async () => {
    library.failNext.microphone = Object.assign(new Error('Requested device not found'), {
      name: 'NotFoundError',
    });
    await openCall({ via: 'answer' });
    const alert = await screen.findByRole('alert');
    expect(alert.textContent).toContain('No microphone was found.');
    expect(document.querySelector('[data-call-window="call"]')).not.toBeNull();
    act(() => {
      library.room.addRemote(OTHER);
    });
    expect(await screen.findByRole('group', { name: 'Ayşe Yılmaz' })).toBeTruthy();
  });

  test('a call started with "call", whose camera fails when turned on: said, the call goes on', async () => {
    await openCall({ via: 'ring' });
    await waitFor(() => {
      expect(library.room.localParticipant.published.map(([, s]) => s)).toEqual(['microphone']);
    });
    library.failNext.camera = Object.assign(new Error('Could not start Webcam 4711'), {
      name: 'NotReadableError',
    });
    await userEvent.click(screen.getByRole('button', { name: 'Camera' }));
    expect((await screen.findByRole('alert')).textContent).toContain('camera could not be started');
    // The administrator's report: the error's name and which device; not its message, nothing else.
    expect(reports).toEqual([
      {
        kind: 'operation_failed',
        message: 'NotReadableError: camera could not be opened',
        occurredAt: expect.any(Number) as number,
        platform: 'web',
        appVersion: '1.0.0',
        context: { source: 'error', device: 'camera' },
      },
    ]);
    expect(document.querySelector('[data-call-window="call"]')).not.toBeNull();
    expect(library.room.localParticipant.published.map(([, s]) => s)).toEqual(['microphone']);
  });

  test('a device that ended while still listed is told by our own name for it; unplugged or withdrawn, it is not', async () => {
    let permission: PermissionState = 'granted';
    let listed: Partial<MediaDeviceInfo>[] = [];
    Object.defineProperty(navigator, 'mediaDevices', {
      configurable: true,
      value: {
        enumerateDevices: () => Promise.resolve(listed),
        addEventListener: () => undefined,
        removeEventListener: () => undefined,
      },
    });
    Object.defineProperty(navigator, 'permissions', {
      configurable: true,
      value: { query: () => Promise.resolve({ state: permission }) },
    });
    try {
      const mic = { kind: 'audioinput', deviceId: 'default', label: 'Headset 4711' } as const;
      const taken = { ...mic, groupId: 'group-1' };
      await openCall({ via: 'ring' });
      await waitFor(() => {
        expect(library.room.localParticipant.published).toHaveLength(1);
      });
      const toggle = screen.getByRole('button', { name: 'Microphone' });
      const endWith = async (
        devices: Partial<MediaDeviceInfo>[],
        state: PermissionState = 'granted',
      ): Promise<void> => {
        listed = devices;
        permission = state;
        library.tracks[0]?.end();
        const alert = await screen.findByRole('alert');
        expect(alert.textContent).toContain(
          devices.length === 0 ? 'No microphone was found.' : 'microphone could not be started',
        );
        await act(async () => {
          await new Promise((resolve) => setTimeout(resolve, 0));
        });
        // On again: the next end is a new one.
        await userEvent.click(toggle);
        await waitFor(() => {
          expect(screen.queryByRole('alert')).toBeNull();
        });
      };
      // Unplugged and the only one; unplugged, and "default" now stands for another microphone;
      // the browser's permission taken back.
      await endWith([]);
      await endWith([{ ...mic, groupId: 'group-2' }]);
      await endWith([taken], 'denied');
      expect(reports).toEqual([]);
      await endWith([taken]);
      expect(reports).toEqual([
        {
          kind: 'operation_failed',
          message: 'TrackEnded: microphone ended after opening',
          occurredAt: expect.any(Number) as number,
          platform: 'web',
          appVersion: '1.0.0',
          context: { source: 'error', device: 'microphone' },
        },
      ]);
    } finally {
      Reflect.deleteProperty(navigator, 'mediaDevices');
      Reflect.deleteProperty(navigator, 'permissions');
    }
  });

  test('a camera chosen in the menu while it is off: marked there, nothing captured; turned on, it is the one', async () => {
    Object.defineProperty(navigator, 'mediaDevices', {
      configurable: true,
      value: {
        enumerateDevices: () =>
          Promise.resolve([
            { kind: 'videoinput', deviceId: 'built-in', label: 'Built-in camera' },
            { kind: 'videoinput', deviceId: 'usb', label: 'USB camera' },
          ]),
        addEventListener: () => undefined,
        removeEventListener: () => undefined,
      },
    });
    try {
      await openCall({ via: 'answer' });
      const more = await screen.findByRole('button', { name: 'More actions' });
      await userEvent.click(more);
      await userEvent.click(await screen.findByRole('menuitemradio', { name: 'USB camera' }));
      await userEvent.click(more);
      const chosen = await screen.findByRole('menuitemradio', { name: 'USB camera' });
      expect(chosen.getAttribute('aria-checked')).toBe('true');
      await userEvent.keyboard('{Escape}');
      const camera = screen.getByRole('button', { name: 'Camera' });
      expect(camera.getAttribute('aria-pressed')).toBe('false');
      expect(library.tracks.map((t) => t.kind)).toEqual(['audio']);
      await userEvent.click(camera);
      await waitFor(() => {
        expect(library.tracks.map((t) => t.deviceId)).toEqual([undefined, 'usb']);
      });
    } finally {
      Reflect.deleteProperty(navigator, 'mediaDevices');
    }
  });

  test('the check before the camera was ever allowed: said so, never "not found"; once allowed and none there, "not found"', async () => {
    const mic = { kind: 'audioinput', deviceId: 'default', label: 'Built-in microphone' } as const;
    const browser = fakeBrowser(
      // As Edge and Chrome before a grant: an entry of the kind, without id and label.
      [mic, { kind: 'videoinput', deviceId: '', label: '' }],
      { microphone: 'granted', camera: 'prompt' },
    );
    try {
      await openCall();
      expect(await screen.findByText(/^The camera has not been allowed yet\./)).toBeTruthy();
      expect(screen.queryByText(/found/)).toBeNull();
      // Not even an entry, still not allowed: not said either (nobody has asked for one).
      browser.devices = [mic];
      await browser.changed();
      expect(screen.queryByText(/No camera/)).toBeNull();
      // Refused before this call: the refusal's words and what to do, without an attempt.
      browser.permissions.camera = 'denied';
      await browser.changed();
      expect(await screen.findByText('Camera permission was refused.')).toBeTruthy();
      expect(screen.getByText(/^The browser does not allow the camera/)).toBeTruthy();
      browser.permissions.camera = 'granted';
      await browser.changed();
      expect(await screen.findByText('No camera found.')).toBeTruthy();
    } finally {
      browser.restore();
    }
  });

  test('the menu of a call says the same, also of the speakers', async () => {
    const browser = fakeBrowser(
      [
        { kind: 'audioinput', deviceId: '', label: '' },
        { kind: 'videoinput', deviceId: '', label: '' },
        { kind: 'audiooutput', deviceId: '', label: '' },
      ],
      { microphone: 'prompt', camera: 'prompt' },
    );
    Object.defineProperty(HTMLMediaElement.prototype, 'setSinkId', {
      configurable: true,
      value: () => Promise.resolve(),
    });
    try {
      await openCall({ via: 'answer' });
      await userEvent.click(await screen.findByRole('button', { name: 'More actions' }));
      const menu = await screen.findByRole('menu');
      expect(menu.textContent).toContain('The microphone has not been allowed yet.');
      expect(menu.textContent).toContain('The camera has not been allowed yet.');
      expect(menu.textContent).toContain('listed once the microphone is allowed');
      expect(menu.textContent).not.toMatch(/found/);
    } finally {
      Reflect.deleteProperty(HTMLMediaElement.prototype, 'setSinkId');
      browser.restore();
    }
  });

  test('a camera that cannot be opened in a switch: the menu marks the one in use; "Try again" tries the chosen one', async () => {
    const browser = fakeBrowser(
      [
        { kind: 'videoinput', deviceId: 'built-in', label: 'Built-in camera' },
        { kind: 'videoinput', deviceId: 'usb', label: 'USB camera' },
      ],
      { microphone: 'granted', camera: 'granted' },
    );
    window.localStorage.setItem(DEVICE_PREFS_KEY, JSON.stringify({ camera: 'built-in' }));
    const marked = async (): Promise<string | null | undefined> => {
      await userEvent.click(screen.getByRole('button', { name: 'More actions' }));
      const items = await screen.findAllByRole('menuitemradio');
      const name = items.find((item) => item.getAttribute('aria-checked') === 'true')?.textContent;
      await userEvent.keyboard('{Escape}');
      return name;
    };
    try {
      await openCall({ via: 'answer' });
      const camera = await screen.findByRole('button', { name: 'Camera' });
      await userEvent.click(camera);
      await waitFor(() => {
        expect(camera.getAttribute('aria-pressed')).toBe('true');
      });
      library.refused.set(
        'usb',
        Object.assign(new Error('Could not start'), { name: 'NotReadableError' }),
      );
      await userEvent.click(screen.getByRole('button', { name: 'More actions' }));
      await userEvent.click(await screen.findByRole('menuitemradio', { name: 'USB camera' }));
      expect((await screen.findByRole('alert')).textContent).toContain('could not be started');
      expect(camera.getAttribute('aria-pressed')).toBe('true');
      expect(await marked()).toBe('Built-in camera');
      // Still refused: tried, and said again.
      await userEvent.click(screen.getByRole('button', { name: 'Try again' }));
      await waitFor(() => {
        expect(reports.map((report) => report.message)).toHaveLength(1);
      });
      expect(screen.getByRole('alert')).toBeTruthy();
      library.refused.clear();
      await userEvent.click(screen.getByRole('button', { name: 'Try again' }));
      await waitFor(() => {
        expect(screen.queryByRole('alert')).toBeNull();
      });
      expect(await marked()).toBe('USB camera');
    } finally {
      browser.restore();
    }
  });

  test("the call's length comes from the entry, not from the device's wall clock", async () => {
    window.localStorage.setItem(DEVICE_PREFS_KEY, JSON.stringify({ check: false }));
    const wall = vi.spyOn(Date, 'now').mockReturnValue(Date.now() - 600_000); // ten minutes behind
    await openCall({ beganAt: performance.now() - 65_000 });
    expect(await screen.findByText(/^1:0[5-7]$/)).toBeTruthy();
    wall.mockRestore();
  });

  test('a refused microphone is said in a sentence a person can act on', async () => {
    library.failNext.microphone = Object.assign(new Error('Permission denied'), {
      name: 'NotAllowedError',
    });
    window.localStorage.setItem(DEVICE_PREFS_KEY, JSON.stringify({ check: false }));
    await openCall();
    const alert = await screen.findByRole('alert');
    expect(alert.textContent).toContain('The browser does not allow the microphone.');
    expect(reports).toEqual([]);
  });

  test('minimised to the strip and restored; the call goes on', async () => {
    window.localStorage.setItem(DEVICE_PREFS_KEY, JSON.stringify({ check: false }));
    await openCall();
    await userEvent.click(await screen.findByRole('button', { name: 'Minimise' }));
    expect(document.querySelector('[data-call-window="minimised"]')).not.toBeNull();
    expect(library.tracks[0]?.stopped).toBe(false);
    await userEvent.click(screen.getByRole('button', { name: 'Return to call' }));
    expect(document.querySelector('[data-call-window="call"]')).not.toBeNull();
  });

  test('Leave releases every device (the camera light goes out)', async () => {
    window.localStorage.setItem(DEVICE_PREFS_KEY, JSON.stringify({ check: false, cameraOn: true }));
    await openCall();
    await waitFor(() => {
      expect(library.tracks).toHaveLength(2);
    });
    await userEvent.click(screen.getByRole('button', { name: 'Leave' }));
    await waitFor(() => {
      expect(library.tracks.map((t) => t.stopped)).toEqual([true, true]);
    });
    expect(document.querySelector('[data-call-window]')).toBeNull();
  });

  test('End for everyone is asked once', async () => {
    window.localStorage.setItem(DEVICE_PREFS_KEY, JSON.stringify({ check: false }));
    await openCall();
    await userEvent.click(await screen.findByRole('button', { name: 'End for everyone' }));
    expect(calls.requests.map((r) => r.method)).not.toContain('end');
    const dialog = await screen.findByRole('dialog', { name: 'End the call for everyone?' });
    await userEvent.click(within(dialog, 'End for everyone'));
    expect(calls.requests.map((r) => r.method)).toContain('end');
  });

  test('out of the call: why, in a sentence', async () => {
    await openCall();
    await screen.findByRole('button', { name: 'Join' });
    act(() => {
      calls.out('elsewhere');
    });
    expect(await screen.findByText('The call continues on another of your devices.')).toBeTruthy();
    expect(library.tracks.every((t) => t.stopped)).toBe(true);
  });
});

function within(root: HTMLElement, name: string): HTMLElement {
  const button = [...root.querySelectorAll('button')].find((b) => b.textContent === name);
  if (button === undefined) throw new Error(`no button ${name}`);
  return button;
}
