// The meeting's views in the call window (features/calls/meeting), with the media library faked
// behind its wrapper: the grid's paging and what is subscribed; each host control for host,
// co-host, participant and viewer, and each refusal's sentence; a webinar's viewer with no
// microphone, camera or share control, promoted and demoted; one shared screen at a time and its
// end; the removed person's window.
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createFakeCallsClient } from '@yanki/core/testing/calls';
import type { FakeCallsClient } from '@yanki/core/testing/calls';
import type { CallMediaPort, CallView } from '@yanki/core/calls';
import { setLocalePreference } from '@yanki/i18n/web';
import { useSyncExternalStore } from 'react';
import { afterEach, beforeAll, beforeEach, describe, expect, test, vi } from 'vitest';
import { PEOPLE_SETTLE_MS } from '../../src/features/calls/meeting/Meeting.tsx';
import { CallWindowFrame } from '../../src/features/calls/room/frame.tsx';
import type { CallMediaOptions } from '../../src/features/calls/room/callMedia.ts';
import { DEVICE_PREFS_KEY } from '../../src/features/calls/room/devices.ts';
import {
  CallWindowHost,
  openCallWindow,
  registerCallWindow,
} from '../../src/features/calls/window.tsx';
import { waitPatiently } from '../patience.ts';
import { FakeChat, OTHER, providers, SELF } from '../timeline/chat.tsx';
import { FakeLibrary, FakeLocalTrack, FakeRemotePublication, FakeTrack } from './fakeMedia.ts';

waitPatiently();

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

const CALL = '0193a2b4-0000-7000-8000-0000000000f1';
/** Sorts before SELF: wins a share started at the same moment. */
const EARLY = '0193a2b4-0000-7000-8000-000000000009';
const THIRD = '0193a2b4-0000-7000-8000-00000000000c';

let calls: FakeCallsClient;
let chat: FakeChat;
let library: FakeLibrary;

function Host() {
  const state = useSyncExternalStore(
    (listener) => calls.subscribe(listener),
    () => calls.getState(),
  );
  return <CallWindowHost calls={calls} current={state.current} />;
}

/** A meeting this device is in, past the check, connected (`canPublish` as the token says). */
async function openMeeting(call: Partial<CallView> = {}, canPublish = true): Promise<void> {
  if (window.localStorage.getItem(DEVICE_PREFS_KEY) === null)
    window.localStorage.setItem(DEVICE_PREFS_KEY, JSON.stringify({ check: false }));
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
      {
        kind: 'meeting',
        startedBy: SELF,
        role: 'host',
        canEnd: true,
        title: 'Weekly',
        ...call,
      },
      { via: 'meeting' },
    );
    openCallWindow(view);
  });
  await waitFor(() => {
    expect(calls.port).not.toBeNull();
  });
  act(() => {
    first?.connect({ url: 'wss://yanki.corp.example/media/n1', token: 'test-media-token' });
    library.room.localParticipant.permissions = { canPublish, canSubscribe: true };
    library.room.joined();
  });
  await screen.findByRole('button', { name: 'Leave' });
}

/** Opens the tile menu of `name` and returns its items' texts. */
async function tileMenu(name: string): Promise<string[]> {
  await userEvent.click(await screen.findByRole('button', { name: `${name}: actions` }));
  const menu = await screen.findByRole('menu');
  return within(menu)
    .getAllByRole('menuitem')
    .map((item) => item.textContent);
}

beforeAll(async () => {
  await import('../../src/features/calls/room/CallRoom.tsx');
  await import('../../src/features/calls/meeting/Meeting.tsx');
}, 30_000);

beforeEach(() => {
  setLocalePreference('en');
  registerCallWindow(CallWindowFrame);
  chat = new FakeChat();
  chat.directory.remember([
    { id: OTHER, displayName: 'Ayşe Yılmaz', active: true },
    { id: SELF, displayName: 'Test User', active: true },
    { id: EARLY, displayName: 'Early Bird', active: true },
    { id: THIRD, displayName: 'Can Demir', active: true },
  ]);
  calls = createFakeCallsClient();
  library = new FakeLibrary();
  shared.library.current = library;
  Object.defineProperty(navigator, 'mediaDevices', {
    configurable: true,
    value: {
      getDisplayMedia: () => Promise.reject(new Error('not here')),
      addEventListener: () => undefined,
      removeEventListener: () => undefined,
    },
  });
});

afterEach(() => {
  cleanup();
  vi.useRealTimers();
  window.localStorage.clear();
  Reflect.deleteProperty(navigator, 'mediaDevices');
});

describe('many people on screen', () => {
  test('thirty people: one page at a time, and only the page’s cameras are subscribed', async () => {
    await openMeeting();
    const people = Array.from(
      { length: 30 },
      (_, i) => `0193a2b4-0000-7000-8000-1000000000${String(i).padStart(2, '0')}`,
    );
    act(() => {
      for (const id of people) library.room.addRemote(id, true);
    });
    const wanted = (): number =>
      people.filter(
        (id) =>
          (
            library.room.remoteParticipants
              .get(id)
              ?.getTrackPublication('camera') as FakeRemotePublication
          ).isDesired,
      ).length;
    // Sixteen tiles a page: this device and fifteen others.
    await waitFor(() => {
      expect(wanted()).toBe(15);
    });
    expect(screen.getByText('Page 1 of 2')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Next page' }));
    await waitFor(() => {
      expect(wanted()).toBe(15);
    });
    expect(
      (
        library.room.remoteParticipants
          .get(people[0] ?? '')
          ?.getTrackPublication('camera') as FakeRemotePublication
      ).isDesired,
    ).toBe(false);
  });
});

describe('the speaker view', () => {
  test('switched to, it shows another person large, never this device', async () => {
    await openMeeting();
    act(() => {
      library.room.addRemote(OTHER, true);
    });
    await screen.findByRole('group', { name: 'Ayşe Yılmaz' });
    await userEvent.click(screen.getByRole('button', { name: 'Speaker view' }));
    // At once, before the speaker rule's first look.
    expect(document.querySelector(`[data-call-tile="${OTHER}"]`)?.className).toContain(
      'yc:size-full',
    );
    expect(document.querySelector('[data-call-tile="self"]')?.className ?? '').not.toContain(
      'yc:size-full',
    );
  });
});

describe('the host’s controls', () => {
  test('the host: mute (said as such), make co-host, remove (asked once)', async () => {
    calls.setParticipants(CALL, [
      { userId: SELF, state: 'joined', role: 'host' },
      { userId: OTHER, state: 'joined', role: 'participant' },
    ]);
    await openMeeting();
    act(() => {
      library.room.addRemote(OTHER);
    });
    await waitFor(() => {
      expect(calls.requests.some((r) => r.method === 'read')).toBe(true);
    });
    const items = await tileMenu('Ayşe Yılmaz');
    expect(items).toEqual([
      'Pin',
      'Mute (they can turn their microphone back on)',
      'Make co-host',
      'Remove from the meeting',
    ]);
    await userEvent.click(screen.getByRole('menuitem', { name: 'Remove from the meeting' }));
    expect(calls.requests.some((r) => r.method === 'remove')).toBe(false);
    const dialog = await screen.findByRole('dialog', {
      name: 'Remove Ayşe Yılmaz from the meeting?',
    });
    await userEvent.click(within(dialog).getByRole('button', { name: 'Remove' }));
    expect(calls.requests.filter((r) => r.method === 'remove').map((r) => r.args)).toEqual([
      [CALL, OTHER],
    ]);
    expect(await screen.findByText('Ayşe Yılmaz was removed from the meeting.')).toBeTruthy();
  });

  describe('when the people are read', () => {
    const reads = (): number => calls.requests.filter((r) => r.method === 'read').length;
    /** Lets this much of the page's time pass, and what is due in it happen. */
    const pass = (ms: number): Promise<void> =>
      act(async () => {
        await vi.advanceTimersByTimeAsync(ms);
      });
    /** `tileMenu`, without a wait: the menu opens with the press. */
    const pressed = (name: string): (string | null)[] => {
      fireEvent.keyDown(screen.getByRole('button', { name: `${name}: actions` }), { key: 'Enter' });
      return within(screen.getByRole('menu'))
        .getAllByRole('menuitem')
        .map((item) => item.textContent);
    };
    /**
     * The meeting once the window has read the call and the people list its first people; from here
     * on time passes only by `pass`.
     */
    const openStill = async (): Promise<void> => {
      await openMeeting();
      await waitFor(() => {
        expect(reads()).toBe(2);
      });
      vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    };

    test('after a control the people are read at once and the menu offers the way back; an arrival still waits for the room to settle', async () => {
      const seated = (role: 'participant' | 'cohost') => {
        calls.setParticipants(CALL, [
          { userId: SELF, state: 'joined', role: 'host' },
          { userId: OTHER, state: 'joined', role },
        ]);
      };
      seated('participant');
      await openStill();
      act(() => {
        library.room.addRemote(OTHER);
      });
      await pass(PEOPLE_SETTLE_MS);
      const before = reads();

      expect(pressed('Ayşe Yılmaz')).toContain('Make co-host');
      seated('cohost');
      fireEvent.click(screen.getByRole('menuitem', { name: 'Make co-host' }));
      await pass(0);
      expect(reads()).toBe(before + 1);
      expect(pressed('Ayşe Yılmaz')).toContain('Remove as co-host');
      fireEvent.keyDown(screen.getByRole('menu'), { key: 'Escape' });
      // One read for the control, not a second one after the settle time.
      await pass(PEOPLE_SETTLE_MS * 2);
      expect(reads()).toBe(before + 1);

      act(() => {
        library.room.addRemote(THIRD);
      });
      await pass(PEOPLE_SETTLE_MS - 1);
      expect(reads()).toBe(before + 1);
      await pass(1);
      expect(reads()).toBe(before + 2);
    });

    test('a control soon after a departure is read at once, and the settled room is still read', async () => {
      calls.setParticipants(CALL, [
        { userId: SELF, state: 'joined', role: 'host' },
        { userId: OTHER, state: 'joined', role: 'participant' },
      ]);
      await openStill();
      act(() => {
        library.room.addRemote(OTHER);
        library.room.addRemote(THIRD);
      });
      await pass(PEOPLE_SETTLE_MS);
      const before = reads();
      pressed('Ayşe Yılmaz');
      act(() => {
        library.room.remoteParticipants.delete(THIRD);
        library.room.emit('participantDisconnected');
      });
      fireEvent.click(screen.getByRole('menuitem', { name: 'Make co-host' }));
      await pass(0);
      expect(reads()).toBe(before + 1);
      // The server may not have recorded the departure when the control's read ran.
      await pass(PEOPLE_SETTLE_MS);
      expect(reads()).toBe(before + 2);
    });
  });

  test('a mute the media node did not carry out (503) is said, not taken for a fault', async () => {
    calls.setParticipants(CALL, [{ userId: OTHER, state: 'joined', role: 'participant' }]);
    await openMeeting();
    act(() => {
      library.room.addRemote(OTHER);
    });
    calls.refuseNext('mute', 'media-unavailable');
    await tileMenu('Ayşe Yılmaz');
    await userEvent.click(
      screen.getByRole('menuitem', { name: 'Mute (they can turn their microphone back on)' }),
    );
    expect(
      await screen.findByText(
        'The media server did not answer; Ayşe Yılmaz was not muted. Try again in a moment.',
      ),
    ).toBeTruthy();
    expect(screen.queryByText(/call has ended/i)).toBeNull();
  });

  test('a co-host cannot make co-hosts nor remove the host; a participant has no host control', async () => {
    calls.setParticipants(CALL, [
      { userId: OTHER, state: 'joined', role: 'host' },
      { userId: THIRD, state: 'joined', role: 'participant' },
    ]);
    await openMeeting({ startedBy: OTHER, role: 'cohost' });
    act(() => {
      library.room.addRemote(OTHER);
      library.room.addRemote(THIRD);
    });
    await waitFor(() => {
      expect(calls.requests.some((r) => r.method === 'read')).toBe(true);
    });
    expect(await tileMenu('Ayşe Yılmaz')).toEqual([
      'Pin',
      'Mute (they can turn their microphone back on)',
    ]);
    await userEvent.keyboard('{Escape}');
    expect(await tileMenu('Can Demir')).toEqual([
      'Pin',
      'Mute (they can turn their microphone back on)',
      'Remove from the meeting',
    ]);
    cleanup();

    calls = createFakeCallsClient();
    library = new FakeLibrary();
    shared.library.current = library;
    await openMeeting({ startedBy: OTHER, role: 'participant', canEnd: false });
    act(() => {
      library.room.addRemote(OTHER);
    });
    expect(await tileMenu('Ayşe Yılmaz')).toEqual(['Pin']);
    expect(screen.queryByRole('button', { name: 'End for everyone' })).toBeNull();
  });

  test('made co-host with the people list closed: the media server signals it, one list read, told, and the controls come by themselves; unmade, told, and they go (P50, P53)', async () => {
    calls.setParticipants(CALL, [
      { userId: OTHER, state: 'joined', role: 'host' },
      { userId: THIRD, state: 'joined', role: 'participant' },
    ]);
    await openMeeting({ startedBy: OTHER, role: 'participant', canEnd: false });
    act(() => {
      library.room.addRemote(OTHER);
      library.room.addRemote(THIRD);
    });
    expect(await tileMenu('Can Demir')).toEqual(['Pin']);
    await userEvent.keyboard('{Escape}');
    // The person's list of calls (`refresh`) and the call with its people (`read`).
    const lists = (): number => calls.requests.filter((r) => r.method === 'refresh').length;
    const reads = (): number => calls.requests.filter((r) => r.method === 'read').length;
    // P53: the window's first media session connected: one list read (a role changed before it
    // existed reached no session).
    expect(lists()).toBe(1);
    const before = reads();

    // The media server changes this person's metadata: the view reads the list once (the role
    // shown is the read's, never the metadata's: a signal alone changes nothing on screen).
    act(() => {
      library.room.emit('participantMetadataChanged', 'participant:7', { identity: 'me' });
    });
    expect(lists()).toBe(2);
    expect(reads()).toBe(before);
    expect(await tileMenu('Can Demir')).toEqual(['Pin']);
    await userEvent.keyboard('{Escape}');
    // The read's answer: the current call's view carries the role.
    act(() => {
      calls.enter(CALL, { role: 'cohost', canEnd: true }, { via: 'meeting' });
    });
    expect(
      await screen.findByText(
        'You are now a co-host: you can mute people and remove them from the meeting.',
      ),
    ).toBeTruthy();
    // The people are read for the controls (the targets' roles).
    await waitFor(() => {
      expect(reads()).toBeGreaterThan(before);
    });
    expect(await tileMenu('Can Demir')).toEqual([
      'Pin',
      'Mute (they can turn their microphone back on)',
      'Remove from the meeting',
    ]);
    await userEvent.keyboard('{Escape}');

    act(() => {
      library.room.emit('participantMetadataChanged', 'cohost:9', { identity: 'me' });
    });
    expect(lists()).toBe(3);
    act(() => {
      calls.enter(CALL, { role: 'participant', canEnd: false }, { via: 'meeting' });
    });
    expect(await screen.findByText('You are no longer a co-host.')).toBeTruthy();
    expect(await tileMenu('Can Demir')).toEqual(['Pin']);

    // Others' arrivals and a resumed signal read nothing for a participant; a media session
    // that had to join again reads the list once (a signal sent meanwhile would be lost).
    const quiet = reads();
    act(() => {
      library.room.addRemote('0190f0a1-0000-7000-8000-0000000000d4');
      library.room.emit('signalReconnecting');
      library.room.emit('reconnected');
    });
    expect([lists(), reads()]).toEqual([3, quiet]);
    act(() => {
      library.room.emit('reconnecting');
      library.room.emit('reconnected');
    });
    expect([lists(), reads()]).toEqual([4, quiet]);
  });
});

describe('a webinar', () => {
  test('a viewer has no microphone, camera or share control and opens nothing; promoted, the controls appear, still nothing opens', async () => {
    await openMeeting({ webinar: true, role: 'viewer', startedBy: OTHER, canEnd: false }, false);
    for (const name of ['Microphone', 'Camera', 'Screen sharing'])
      expect(screen.queryByRole('button', { name })).toBeNull();
    expect(library.tracks).toHaveLength(0);
    const lists = (): number => calls.requests.filter((r) => r.method === 'refresh').length;
    const before = lists();
    act(() => {
      library.room.localParticipant.permissions = { canPublish: true, canSubscribe: true };
      library.room.emit('participantPermissionsChanged');
    });
    expect(await screen.findByRole('button', { name: 'Microphone' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Screen sharing' })).toBeTruthy();
    expect(library.tracks).toHaveLength(0);
    // The role follows with one read of the person's list of calls (P53).
    expect(lists()).toBe(before + 1);
    act(() => {
      calls.enter(CALL, { role: 'cohost' }, { via: 'meeting' });
    });
    expect(await screen.findByText(/You can speak now/)).toBeTruthy();
  });

  test('a viewer promoted turns on the microphone the menu marks: the remembered one', async () => {
    window.localStorage.setItem(
      DEVICE_PREFS_KEY,
      JSON.stringify({ check: false, microphone: 'headset', cameraOn: true }),
    );
    await openMeeting({ webinar: true, role: 'viewer', startedBy: OTHER, canEnd: false }, false);
    act(() => {
      library.room.localParticipant.permissions = { canPublish: true, canSubscribe: true };
      library.room.emit('participantPermissionsChanged');
    });
    await userEvent.click(await screen.findByRole('button', { name: 'Microphone' }));
    await waitFor(() => {
      expect(library.tracks.map((t) => t.deviceId)).toEqual(['headset']);
    });
  });

  test('demoted twice and promoted between, by the server\'s drop (P28): "Reconnecting", then back as a viewer by itself; never "ended"', async () => {
    await openMeeting({ webinar: true, role: 'cohost', startedBy: OTHER, canEnd: true });
    const demote = async (): Promise<void> => {
      // The server drops the connection (the seat stays); the window waits for the entry.
      act(() => {
        library.room.emit('disconnected', 4);
      });
      expect(await screen.findByText('Reconnecting…')).toBeTruthy();
      expect(calls.signals.at(-1)).toBe('gone');
      expect(document.querySelector('[data-meeting]')).not.toBeNull();
      // The entry reads the call (the role) and places the viewer's pair.
      act(() => {
        calls.enter(CALL, { role: 'viewer' }, { via: 'meeting' });
        calls.port?.connect({ url: 'wss://yanki.corp.example/media/n1', token: 'viewer-token' });
        library.room.localParticipant.permissions = { canPublish: false, canSubscribe: true };
        library.room.joined();
      });
      expect(await screen.findByText(/You are now watching/)).toBeTruthy();
      await waitFor(() => {
        expect(screen.queryByText('Reconnecting…')).toBeNull();
      });
      for (const name of ['Microphone', 'Camera', 'Screen sharing'])
        expect(screen.queryByRole('button', { name })).toBeNull();
      expect(library.room.localParticipant.published).toEqual([]);
    };
    await demote();
    // Promoted on the live connection: the controls come back, the role follows with a read.
    act(() => {
      library.room.localParticipant.permissions = { canPublish: true, canSubscribe: true };
      library.room.emit('participantPermissionsChanged');
      calls.enter(CALL, { role: 'cohost' }, { via: 'meeting' });
    });
    expect(await screen.findByText(/You can speak now/)).toBeTruthy();
    expect(await screen.findByRole('button', { name: 'Microphone' })).toBeTruthy();
    await demote();
    expect(screen.queryByText(/ended/)).toBeNull();
  });
});

describe('screen sharing', () => {
  test('one at a time: while another shares, sharing says why it cannot; the share is the large tile', async () => {
    await openMeeting();
    act(() => {
      library.room.addRemote(OTHER);
      library.room.remoteParticipants
        .get(OTHER)
        ?.publications.set('screen_share', new FakeRemotePublication(new FakeTrack('video')));
      library.room.emit('trackPublished');
    });
    const share = await screen.findByRole('button', { name: 'Screen sharing' });
    expect(share.getAttribute('aria-disabled')).toBe('true');
    expect(document.body.textContent).toContain(
      'Ayşe Yılmaz is sharing their screen. One screen is shared at a time.',
    );
    expect(screen.getByRole('group', { name: 'Screen: Ayşe Yılmaz' })).toBeTruthy();
  });

  test('sharing: said what and stopped with one press; started at the same moment as another, ours stops', async () => {
    const stream = { getSettings: () => ({ displaySurface: 'window' }) };
    await openMeeting();
    // A screen with the browser's settings: a window.
    library.createScreen = () => {
      const track = new FakeLocalTrack('video', undefined);
      Object.defineProperty(track, 'mediaStreamTrack', { value: stream });
      library.screens.push(track);
      return Promise.resolve(track);
    };
    await userEvent.click(screen.getByRole('button', { name: 'Screen sharing' }));
    expect(await screen.findByText('You are sharing a window.')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Stop sharing' }));
    expect(library.screens[0]?.stopped).toBe(true);
    expect(await screen.findByText('Screen sharing ended.')).toBeTruthy();

    await userEvent.click(screen.getByRole('button', { name: 'Screen sharing' }));
    await screen.findByText('You are sharing a window.');
    act(() => {
      library.room.addRemote(EARLY);
      library.room.remoteParticipants
        .get(EARLY)
        ?.publications.set('screen_share', new FakeRemotePublication(new FakeTrack('video')));
      library.room.emit('trackPublished');
    });
    expect(
      await screen.findByText(
        'Early Bird started sharing at the same moment as you; your share stopped.',
      ),
    ).toBeTruthy();
    expect(library.screens[1]?.stopped).toBe(true);
  });
});

describe('out of the meeting', () => {
  test('a person a host removed is told so', async () => {
    await openMeeting({ role: 'participant', startedBy: OTHER });
    act(() => {
      calls.out('removed');
    });
    expect(await screen.findByText('The host removed you from the meeting.')).toBeTruthy();
  });
});
