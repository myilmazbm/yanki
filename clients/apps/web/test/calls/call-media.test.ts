// The call's media wrapper (features/calls/room/callMedia.ts) over a fake library: the library's
// events as the entry's five signals (the study's table), a connection gone while the seat stays
// and a real end, the token reaching nothing but the library, the join's own time limit,
// the tracks moving to a new room and the server's copy checked, a host's mute, and the release of
// every device.
import type { CallMediaSignal } from '@yanki/core/calls';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import {
  createCallMediaSession,
  JOIN_TIMEOUT_MS,
  PUBLISH_CHECK_MS,
  TEARDOWN_WAIT_MS,
} from '../../src/features/calls/room/callMedia.ts';
import type { CallMediaSession } from '../../src/features/calls/room/callMedia.ts';
import type { DeviceProblem } from '../../src/features/calls/room/devices.ts';
import { FakeLibrary } from './fakeMedia.ts';

const URL_A = 'wss://yanki.corp.example/media/n1';
const URL_B = 'wss://yanki.corp.example/media/n2';
const TOKEN = 'eyJhbGciOiJIUzI1NiJ9.secret-media-token.sig';

let library: FakeLibrary;
let signals: CallMediaSignal[];
let played: HTMLMediaElement[];
let media: CallMediaSession;
let openFailures: [string, string][];
let ended: string[];

function session(classify: DeviceProblem = 'failed', listed = true): CallMediaSession {
  return createCallMediaSession({
    library,
    signal: (signal) => signals.push(signal),
    classify: () => Promise.resolve(classify),
    listed: () => Promise.resolve(listed),
    openFailed: (kind, error) => openFailures.push([kind, (error as Error).name]),
    trackEnded: (kind) => ended.push(kind),
    audio: {
      add: (element) => played.push(element),
      remove: (element) => {
        played = played.filter((e) => e !== element);
      },
    },
  });
}

/** Connected, past the check, with microphone and camera published. */
async function inCall(): Promise<void> {
  await media.prepare({ cameraOn: true });
  media.join();
  media.port.connect({ url: URL_A, token: TOKEN });
  library.room.joined();
  await vi.advanceTimersByTimeAsync(0);
}

beforeEach(() => {
  vi.useFakeTimers();
  library = new FakeLibrary();
  signals = [];
  played = [];
  openFailures = [];
  ended = [];
  media = session();
});

afterEach(() => {
  media.dispose();
  vi.useRealTimers();
});

describe('the library and the entry', () => {
  test.each([
    ['signalReconnecting', [], 'lost', 'signal-lost'],
    ['reconnecting', [], 'reconnecting', 'reconnecting'],
    // ours: a leave, or the room a new pair replaced
    ['disconnected', [1], null, 'connected'],
    // gone while the seat may stay (P40 a): the entry places the next pair, whatever its address
    // the right to publish taken back (P28) or a removal
    ['disconnected', [4], 'gone', 'dropped'],
    // the room made again after a node restart (P29), or the call ended
    ['disconnected', [5], 'gone', 'dropped'],
    ['disconnected', [3], 'gone', 'dropped'],
    // a state mismatch
    ['disconnected', [6], 'gone', 'dropped'],
    // the library gave up (2.26.3 gives no reason then)
    ['disconnected', [], 'gone', 'dropped'],
    // another device of the person joined: out
    ['disconnected', [2], 'closed', 'failed'],
  ] as const)('%s %j -> %s', async (event, args, signal, phase) => {
    await inCall();
    library.room.emit(event, ...args);
    expect(signals).toEqual(signal === null ? [] : [signal]);
    expect(media.getSnapshot().phase).toBe(phase);
  });

  test('"reconnected" is "back"; a connect for a new pair reports nothing', async () => {
    await inCall();
    library.room.emit('signalReconnecting');
    library.room.emit('reconnected');
    expect(signals).toEqual(['lost', 'back']);
    media.port.connect({ url: URL_B, token: TOKEN });
    library.room.joined();
    await vi.advanceTimersByTimeAsync(0);
    expect(signals).toEqual(['lost', 'back']);
    expect(media.getSnapshot().phase).toBe('connected');
  });

  test("an older room's events are not this call's", async () => {
    await inCall();
    const old = library.room;
    media.port.connect({ url: URL_B, token: TOKEN });
    old.emit('disconnected', 5);
    old.emit('signalReconnecting');
    expect(signals).toEqual([]);
    expect(old.disconnects).toEqual([false]);
  });

  test('a join that does not connect in time is given up: gone', async () => {
    media.port.connect({ url: URL_A, token: TOKEN });
    await vi.advanceTimersByTimeAsync(JOIN_TIMEOUT_MS - 1);
    expect(signals).toEqual([]);
    await vi.advanceTimersByTimeAsync(1);
    expect(signals).toEqual(['gone']);
    expect(library.room.disconnects).toEqual([false]);
    expect(media.getSnapshot().phase).toBe('dropped');
  });

  test("a refused join is one gone (the library's disconnect, then its rejection)", async () => {
    media.port.connect({ url: URL_A, token: TOKEN });
    library.room.joined(new Error('refused'), 7);
    await vi.advanceTimersByTimeAsync(JOIN_TIMEOUT_MS);
    expect(signals).toEqual(['gone']);
    expect(media.getSnapshot().phase).toBe('dropped');
  });

  test('a real end: the entry disconnects; nothing is reported and every device is released', async () => {
    await inCall();
    const remote = library.room.addRemote('u2');
    expect(played).toHaveLength(1);
    const tracks = [...library.tracks];
    media.port.disconnect();
    expect(signals).toEqual([]);
    expect(tracks.map((t) => t.stopped)).toEqual([true, true]);
    expect(library.room.disconnects).toEqual([false]);
    expect(played).toEqual([]);
    expect(remote.audio.elements.size).toBe(0);
    expect(media.getSnapshot().phase).toBe('idle');
  });
});

describe('the token', () => {
  test('goes to the library and nowhere else: not the picture, not the console, not an error', async () => {
    const spies = (['log', 'info', 'warn', 'error', 'debug'] as const).map((method) =>
      vi.spyOn(console, method).mockImplementation(() => undefined),
    );
    const before = window.location.href;
    media.port.connect({ url: URL_A, token: TOKEN });
    expect(library.room.connected).toEqual({ url: URL_A, token: TOKEN });
    // The library refuses, with an error that names the address and its query.
    library.room.joined(new Error(`could not connect to ${URL_A}/rtc/v1?access_token=${TOKEN}`));
    await vi.advanceTimersByTimeAsync(0);
    expect(signals).toEqual(['gone']);
    const seen = JSON.stringify([media.getSnapshot(), Object.keys(media)]);
    expect(seen).not.toContain(TOKEN);
    for (const spy of spies) expect(JSON.stringify(spy.mock.calls)).not.toContain(TOKEN);
    expect(window.location.href).toBe(before);
    for (const storage of [window.localStorage, window.sessionStorage])
      for (let i = 0; i < storage.length; i += 1)
        expect(storage.getItem(storage.key(i) ?? '')).not.toContain(TOKEN);
    for (const spy of spies) spy.mockRestore();
  });
});

describe('publishing', () => {
  test('nothing is published or played before Join; then both', async () => {
    await media.prepare({ cameraOn: true });
    media.port.connect({ url: URL_A, token: TOKEN });
    library.room.joined();
    await vi.advanceTimersByTimeAsync(0);
    library.room.addRemote('u2');
    expect(library.room.localParticipant.published).toEqual([]);
    expect(played).toEqual([]);
    media.join();
    expect(library.room.localParticipant.published.map(([, s]) => s)).toEqual([
      'microphone',
      'camera',
    ]);
    expect(played).toHaveLength(1);
  });

  test('a new place: the same tracks are published in the new room; one the server did not take is published again', async () => {
    await inCall();
    const [mic, camera] = library.tracks;
    library.room.emit('disconnected', 5);
    media.port.connect({ url: URL_B, token: TOKEN });
    const moved = library.room;
    moved.localParticipant.ignoreNext = 2; // the server holds neither at first
    moved.joined();
    await vi.advanceTimersByTimeAsync(0);
    expect(moved.localParticipant.published.map(([t]) => t)).toEqual([mic, camera]);
    await vi.advanceTimersByTimeAsync(PUBLISH_CHECK_MS);
    expect(moved.localParticipant.published.map(([t]) => t)).toEqual([mic, camera, mic, camera]);
    expect(moved.localParticipant.getTrackPublication('camera')?.track).toBe(camera);
    await vi.advanceTimersByTimeAsync(PUBLISH_CHECK_MS * 3);
    expect(moved.localParticipant.published).toHaveLength(4);
    expect(mic?.stopped).toBe(false);
  });

  test('the old room lets go of the tracks before the new room publishes them, however late it ends', async () => {
    await inCall();
    const old = library.room;
    old.holdDisconnect = true; // a dying node: the old room's end comes late
    media.port.connect({ url: URL_B, token: TOKEN });
    const moved = library.room;
    moved.joined();
    await vi.advanceTimersByTimeAsync(0);
    old.finishDisconnect();
    await vi.advanceTimersByTimeAsync(0);
    expect(library.tracks.map((t) => t.sender)).toEqual([
      moved.localParticipant,
      moved.localParticipant,
    ]);
  });

  test('a publication still on its way in the old room is waited for, at most a while', async () => {
    await inCall();
    const old = library.room;
    old.localParticipant.unpublishTrack = () => new Promise(() => undefined);
    media.port.connect({ url: URL_B, token: TOKEN });
    const moved = library.room;
    moved.joined();
    await vi.advanceTimersByTimeAsync(0);
    expect(moved.localParticipant.published).toEqual([]);
    await vi.advanceTimersByTimeAsync(TEARDOWN_WAIT_MS);
    expect(moved.localParticipant.published.map(([, s]) => s)).toEqual(['microphone', 'camera']);
  });

  test("after the library's own full reconnect the server's copy is checked too", async () => {
    await inCall();
    const room = library.room;
    room.localParticipant.publications.delete('camera');
    room.emit('reconnecting');
    room.emit('reconnected');
    await vi.advanceTimersByTimeAsync(PUBLISH_CHECK_MS);
    expect(room.localParticipant.published.map(([, s]) => s)).toEqual([
      'microphone',
      'camera',
      'camera',
    ]);
  });
});

describe('devices', () => {
  test("a host's mute shows as off; the person turns it on again", async () => {
    await inCall();
    const [mic] = library.tracks;
    void mic?.mute();
    expect(media.getSnapshot().self.micOn).toBe(false);
    await media.setMicrophone(true);
    expect(media.getSnapshot().self.micOn).toBe(true);
  });

  test('the camera off stops it; on opens it again; a failure is said', async () => {
    media = session('in-use');
    await inCall();
    const camera = library.tracks[1];
    await media.setCamera(false);
    expect(camera?.isMuted).toBe(true);
    expect(media.getSnapshot().self.cameraOn).toBe(false);
    if (camera !== undefined) camera.unmuteError = new Error('Could not start video source');
    await media.setCamera(true);
    expect(media.getSnapshot().self.cameraProblem).toBe('in-use');
    expect(media.getSnapshot().self.cameraOn).toBe(false);
  });

  test('a microphone refused is a problem in the picture, never thrown', async () => {
    media = session('denied');
    library.failNext.microphone = Object.assign(new Error('Permission denied'), {
      name: 'NotAllowedError',
    });
    await media.prepare({ cameraOn: false });
    expect(media.getSnapshot().self).toMatchObject({ micOn: false, micProblem: 'denied' });
    // The person's own refusal is no failure to report.
    expect(openFailures).toEqual([]);
  });

  test('each failed opening is told once, however it was opened', async () => {
    const failure = (name: string) => Object.assign(new Error('Webcam 4711 is busy'), { name });
    media = session('in-use');
    library.failNext.microphone = failure('NotReadableError');
    library.failNext.camera = failure('AbortError');
    await media.prepare({ cameraOn: true });
    expect(openFailures).toEqual([
      ['microphone', 'NotReadableError'],
      ['camera', 'AbortError'],
    ]);
    // Pressed again: another opening, another failure. Then it opens: nothing.
    library.failNext.camera = failure('NotReadableError');
    await media.setCamera(true);
    await media.setCamera(true);
    expect(openFailures.slice(2)).toEqual([['camera', 'NotReadableError']]);
    // Turned on again after it was off (the library opens it anew).
    await media.setCamera(false);
    const camera = library.tracks.at(-1);
    if (camera !== undefined) camera.unmuteError = failure('OverconstrainedError');
    await media.setCamera(true);
    expect(openFailures.slice(3)).toEqual([['camera', 'OverconstrainedError']]);
  });

  test('a device taken away is said and is off; turning it on opens it again and the sentence goes', async () => {
    await inCall();
    const [mic, camera] = library.tracks;
    mic?.end();
    camera?.end();
    await vi.advanceTimersByTimeAsync(0);
    expect(media.getSnapshot().self).toMatchObject({
      micOn: false,
      cameraOn: false,
      micProblem: 'in-use',
      cameraProblem: 'in-use',
    });
    // Still listed: told once each, and as no failed opening.
    expect(ended).toEqual(['microphone', 'camera']);
    expect(openFailures).toEqual([]);
    await media.setMicrophone(true);
    await media.setCamera(true);
    expect(media.getSnapshot().self).toMatchObject({ micOn: true, cameraOn: true });
    expect(media.getSnapshot().self.micProblem).toBeUndefined();
    expect(media.getSnapshot().self.cameraProblem).toBeUndefined();
    expect(mic?.ended).toBe(false);
  });

  test('an unplugged device is "none"; the library restarting it ends the sentence', async () => {
    media = session('failed', false);
    await inCall();
    const [mic] = library.tracks;
    mic?.end();
    await vi.advanceTimersByTimeAsync(0);
    expect(media.getSnapshot().self).toMatchObject({ micOn: false, micProblem: 'none' });
    expect(ended).toEqual([]);
    mic?.emit('restarted');
    expect(media.getSnapshot().self.micProblem).toBeUndefined();
  });

  test('a track stopped here is not told as ended, also when its device ends as the call is left', async () => {
    await inCall();
    const [mic, camera] = library.tracks;
    await media.setCamera(false);
    await media.setCamera(true);
    await media.chooseDevice('camera', 'usb-cam');
    // The device ends, and the call is left before the browser's list is read.
    mic?.end();
    media.port.disconnect();
    camera?.end();
    await vi.advanceTimersByTimeAsync(0);
    expect(library.tracks.map((t) => t.stopped)).toEqual([true, true]);
    expect(ended).toEqual([]);
  });

  test('a viewer captures and publishes nothing; given the right, the person turns the microphone on', async () => {
    await media.prepare({ cameraOn: true });
    media.join();
    media.port.connect({ url: URL_A, token: TOKEN });
    const room = library.room;
    room.localParticipant.permissions = { canPublish: false, canSubscribe: true };
    room.joined();
    await vi.advanceTimersByTimeAsync(PUBLISH_CHECK_MS);
    expect(library.tracks.map((t) => t.stopped)).toEqual([true, true]);
    expect(room.localParticipant.published).toEqual([]);
    expect(media.getSnapshot().self).toMatchObject({
      micOn: false,
      cameraOn: false,
      canPublish: false,
    });
    await media.setMicrophone(true);
    expect(library.tracks).toHaveLength(2);
    // A co-host now, on the live connection.
    room.localParticipant.permissions = { canPublish: true, canSubscribe: true };
    room.emit('participantPermissionsChanged');
    expect(media.getSnapshot().self).toMatchObject({ micOn: false, canPublish: true });
    await media.setMicrophone(true);
    expect(room.localParticipant.published.map(([, s]) => s)).toEqual(['microphone']);
    expect(media.getSnapshot().self.micOn).toBe(true);
  });

  test('the right to publish taken back on the live connection stops the capture', async () => {
    await inCall();
    const room = library.room;
    room.localParticipant.permissions = { canPublish: false, canSubscribe: true };
    room.emit('participantPermissionsChanged');
    expect(library.tracks.map((t) => t.stopped)).toEqual([true, true]);
    expect(room.localParticipant.publications.size).toBe(0);
    expect(media.getSnapshot().self).toMatchObject({ micOn: false, cameraOn: false });
  });

  test("P50, P53: this person's metadata changing on a live session asks for one read; every media session that connects asks for one; nothing else does", async () => {
    const recheck = (): number => media.getSnapshot().self.recheck;
    media.join();
    media.port.connect({ url: URL_A, token: TOKEN });
    // The first session's own first value (the library's `previous` is undefined) is no change;
    // its connect is counted once (P53: a role changed before it existed reached no session).
    library.room.emit('participantMetadataChanged', undefined, { identity: 'me' });
    expect(recheck()).toBe(0);
    library.room.joined();
    await vi.advanceTimersByTimeAsync(0);
    expect(recheck()).toBe(1);

    // The server's signal: counted, whatever it says (the value is never looked at). Another
    // person's metadata is not this person's role.
    library.room.emit('participantMetadataChanged', '', { identity: 'me' });
    expect(recheck()).toBe(2);
    library.room.emit('participantMetadataChanged', '', { identity: 'someone-else' });
    expect(recheck()).toBe(2);

    // A resume keeps the session: the server sends its info again, a change is counted once.
    library.room.emit('signalReconnecting');
    library.room.emit('participantMetadataChanged', 'cohost:4', { identity: 'me' });
    library.room.emit('reconnected');
    expect(recheck()).toBe(3);

    // The library's full reconnect is a new session: counted once, also when its join changed the
    // metadata (a signal sent while no session was there is lost, so the read covers both).
    library.room.emit('reconnecting');
    library.room.emit('participantMetadataChanged', 'participant:5', { identity: 'me' });
    library.room.emit('reconnected');
    expect(recheck()).toBe(4);

    // A new pair after a connection that worked: counted once when it connects.
    library.room.emit('disconnected', 4);
    media.port.connect({ url: URL_B, token: TOKEN });
    library.room.emit('participantMetadataChanged', undefined, { identity: 'me' });
    library.room.emit('participantMetadataChanged', 'cohost:6', { identity: 'me' });
    expect(recheck()).toBe(4);
    library.room.joined();
    await vi.advanceTimersByTimeAsync(0);
    expect(recheck()).toBe(5);
  });

  test('another microphone replaces the track in place', async () => {
    await inCall();
    await media.chooseDevice('microphone', 'headset');
    expect(library.tracks[0]?.deviceId).toBe('headset');
    expect(library.tracks).toHaveLength(2);
  });

  test('a switch that fails leaves the kind off, not silently on; "try again" opens the chosen device', async () => {
    media = session('in-use');
    await inCall();
    const [mic, camera] = library.tracks;
    if (mic === undefined || camera === undefined) throw new Error('no tracks');
    mic.switchError = new Error('Could not start audio source');
    await media.chooseDevice('microphone', 'headset');
    expect(media.getSnapshot().self).toMatchObject({ micOn: false, micProblem: 'in-use' });
    await media.setMicrophone(true);
    expect(media.getSnapshot().self.micOn).toBe(true);
    expect(media.getSnapshot().self.micProblem).toBeUndefined();
    expect(mic).toMatchObject({ ended: false, deviceId: 'headset' });

    // The same for a device chosen while the kind was being turned on.
    await media.setCamera(false);
    camera.switchError = new Error('Could not start video source');
    const on = media.setCamera(true);
    await media.chooseDevice('camera', 'usb');
    await on;
    expect(camera.switchError).toBeUndefined();
    expect(media.getSnapshot().self).toMatchObject({ cameraOn: false, cameraProblem: 'in-use' });
    await media.setCamera(true);
    expect(media.getSnapshot().self.cameraOn).toBe(true);
    expect(camera).toMatchObject({ ended: false, deviceId: 'usb' });
  });

  test.each([
    ['microphone', 'setMicrophone', 0],
    ['camera', 'setCamera', 1],
  ] as const)(
    'a %s that cannot be opened in a switch: the one in use keeps running and stays the one in use; the failure is said and told',
    async (kind, set, index) => {
      media = session('in-use');
      await inCall();
      const track = library.tracks[index];
      const view = (): unknown[] => {
        const { self } = media.getSnapshot();
        return kind === 'microphone'
          ? [self.micOn, self.micProblem, self.micDevice]
          : [self.cameraOn, self.cameraProblem, self.cameraDevice];
      };
      await media.chooseDevice(kind, 'built-in');
      expect(view()).toEqual([true, undefined, 'built-in']);
      const failure = Object.assign(new Error('busy'), { name: 'NotReadableError' });
      library.refused.set('headset', failure);
      await media.chooseDevice(kind, 'headset');
      expect(track).toMatchObject({ ended: false, isMuted: false, deviceId: 'built-in' });
      expect(view()).toEqual([true, 'in-use', 'built-in']);
      expect(openFailures).toEqual([[kind, 'NotReadableError']]);
      // Off and on again: still the one that works.
      await media[set](false);
      expect(view()[2]).toBe('built-in');
      await media[set](true);
      expect(view()).toEqual([true, undefined, 'built-in']);
      // Free now: chosen again, it is the one; what was tried first is let go.
      library.refused.clear();
      await media.chooseDevice(kind, 'headset');
      expect(track).toMatchObject({ ended: false, isMuted: false, deviceId: 'headset' });
      expect(view()).toEqual([true, undefined, 'headset']);
      expect(library.tried.map((t) => t.stopped)).toEqual(library.tried.map(() => true));
    },
  );

  test('turned off, or the call left, while another device is being tried: nothing is opened on the track', async () => {
    await inCall();
    const [, camera] = library.tracks;
    const finish: (() => void)[] = [];
    const open = library.createCamera.bind(library);
    library.createCamera = (id) =>
      new Promise((resolve) => {
        finish.push(() => void open(id).then(resolve));
      });
    const first = media.chooseDevice('camera', 'usb');
    await media.setCamera(false);
    finish[0]?.();
    await first;
    expect(media.getSnapshot().self).toMatchObject({ cameraOn: false, cameraDevice: 'usb' });
    expect(camera?.restarts).toEqual([]);
    await media.setCamera(true);
    expect(camera?.deviceId).toBe('usb');
    // Turned off between the library's old capture and the new one: the new one is not left open.
    library.createCamera = open;
    if (camera !== undefined) camera.beforeOpen = () => media.setCamera(false);
    await media.chooseDevice('camera', 'third');
    expect(camera).toMatchObject({ deviceId: 'third', isMuted: true, ended: true });
    if (camera !== undefined) camera.beforeOpen = undefined;
    await media.setCamera(true);
    expect(camera).toMatchObject({ deviceId: 'third', isMuted: false, ended: false });
    library.createCamera = (id) =>
      new Promise((resolve) => {
        finish.push(() => void open(id).then(resolve));
      });
    const second = media.chooseDevice('camera', 'other');
    media.port.disconnect();
    finish[1]?.();
    await second;
    expect(camera).toMatchObject({ stopped: true, deviceId: 'third' });
    expect(library.tried.map((t) => t.stopped)).toEqual([true, true, true]);
  });

  test.each([
    ['microphone', 'setMicrophone', 0],
    ['camera', 'setCamera', 1],
  ] as const)(
    'the chosen %s was unplugged: turned on, the default opens and nothing is said; back, it is the one again',
    async (kind, set, index) => {
      let there = true;
      media = createCallMediaSession({
        library,
        signal: () => undefined,
        classify: () => Promise.resolve('none'),
        listed: () => Promise.resolve(there),
        openFailed: (failed) => openFailures.push([failed, '']),
        audio: { add: () => undefined, remove: () => undefined },
      });
      await inCall();
      const track = library.tracks[index];
      const view = (): unknown[] => {
        const { self } = media.getSnapshot();
        return kind === 'microphone'
          ? [self.micOn, self.micProblem, self.micDevice]
          : [self.cameraOn, self.cameraProblem, self.cameraDevice];
      };
      await media.chooseDevice(kind, 'usb');
      there = false;
      library.refused.set('usb', new Error('gone'));
      track?.end();
      await vi.advanceTimersByTimeAsync(0);
      expect(view()).toEqual([false, 'none', 'usb']);
      await media[set](true);
      expect(view()).toEqual([true, undefined, 'default']);
      expect(openFailures).toEqual([]);
      await media[set](false);
      there = true;
      library.refused.clear();
      await media[set](true);
      expect(view()).toEqual([true, undefined, 'usb']);
      // Still listed and refused: no other device stands in for it.
      await media[set](false);
      library.refused.set('usb', new Error('busy'));
      track?.end();
      await vi.advanceTimersByTimeAsync(0);
      await media[set](true);
      expect(view()).toEqual([false, 'none', 'usb']);
      expect(openFailures).toHaveLength(1);
    },
  );

  test.each([1, 2])(
    'the call left while the device list is asked (the %i. time) as the camera is turned on: nothing is opened',
    async (asked) => {
      const answers: ((there: boolean) => void)[] = [];
      media = createCallMediaSession({
        library,
        signal: () => undefined,
        classify: () => Promise.resolve('none'),
        listed: () => new Promise((resolve) => answers.push(resolve)),
        openFailed: (failed) => openFailures.push([failed, '']),
        audio: { add: () => undefined, remove: () => undefined },
      });
      await inCall();
      const [, camera] = library.tracks;
      await media.chooseDevice('camera', 'usb');
      await media.setCamera(false);
      const before = camera?.restarts.length;
      // Asked before the chosen device is opened, and again when it could not be.
      if (asked === 2) library.refused.set('usb', new Error('gone'));
      const on = media.setCamera(true);
      if (asked === 2) {
        answers[0]?.(true);
        await vi.advanceTimersByTimeAsync(0);
      }
      expect(answers).toHaveLength(asked);
      media.port.disconnect();
      answers[asked - 1]?.(asked === 1);
      await on;
      expect(camera).toMatchObject({ stopped: true, isMuted: true });
      expect(camera?.mediaStreamTrack.readyState).toBe('ended');
      expect(camera?.restarts).toHaveLength(before ?? -1);
      expect(openFailures).toEqual([]);
    },
  );

  test.each([
    ['the person', () => media.setMicrophone(false)],
    ['a host', () => library.tracks[0]?.mute()],
  ] as const)(
    "turned off by %s after a switch that failed: the problem was that switch's and is over",
    async (_, off) => {
      media = session('in-use');
      await inCall();
      library.refused.set('headset', new Error('busy'));
      await media.chooseDevice('microphone', 'headset');
      expect(media.getSnapshot().self).toMatchObject({ micOn: true, micProblem: 'in-use' });
      await off();
      const { self } = media.getSnapshot();
      expect([self.micOn, self.micProblem]).toEqual([false, undefined]);
    },
  );

  test('turned off while a failed switch is being classified: said, and turning it on tries the chosen one', async () => {
    let answer: ((problem: DeviceProblem) => void) | undefined;
    media = createCallMediaSession({
      library,
      signal: () => undefined,
      classify: () => new Promise((resolve) => (answer = resolve)),
      audio: { add: () => undefined, remove: () => undefined },
    });
    await inCall();
    library.refused.set('headset', new Error('busy'));
    const choosing = media.chooseDevice('microphone', 'headset');
    await vi.advanceTimersByTimeAsync(0);
    await media.setMicrophone(false);
    answer?.('in-use');
    await choosing;
    expect(media.getSnapshot().self).toMatchObject({ micOn: false, micProblem: 'in-use' });
    library.refused.clear();
    await media.setMicrophone(true);
    expect(library.tracks[0]).toMatchObject({ isMuted: false, deviceId: 'headset' });
    expect(media.getSnapshot().self.micProblem).toBeUndefined();
  });

  test('another device chosen while a switch is failing: the later one decides', async () => {
    media = session('in-use');
    await inCall();
    const [, camera] = library.tracks;
    if (camera === undefined) throw new Error('no camera');
    library.refused.set('busy', new Error('Could not start video source'));
    const first = media.chooseDevice('camera', 'busy');
    await media.chooseDevice('camera', 'usb');
    await first;
    expect(media.getSnapshot().self.cameraOn).toBe(true);
    expect(media.getSnapshot().self.cameraProblem).toBeUndefined();
    expect(camera).toMatchObject({ ended: false, deviceId: 'usb' });
  });

  test("another device chosen for a kind that is off ends the old device's sentence and captures nothing", async () => {
    media = session('none', false);
    library.failNext.camera = new Error('Requested device not found');
    await inCall();
    const [mic] = library.tracks;
    // Unplugged (the track stays, off), and a camera that never opened (no track).
    mic?.end();
    await vi.advanceTimersByTimeAsync(0);
    expect(media.getSnapshot().self).toMatchObject({ micProblem: 'none', cameraProblem: 'none' });
    let told = 0;
    media.subscribe(() => (told += 1));
    await media.chooseDevice('microphone', 'built-in');
    expect(media.getSnapshot().self.micProblem).toBeUndefined();
    await media.chooseDevice('camera', 'usb');
    expect(media.getSnapshot().self.cameraProblem).toBeUndefined();
    expect(told).toBe(2);
    expect(media.getSnapshot().self).toMatchObject({ micOn: false, cameraOn: false });
    expect(mic?.restarts).toEqual([]);
    expect(library.tracks).toHaveLength(1);
  });

  test.each([
    ['microphone', 'setMicrophone'],
    ['camera', 'setCamera'],
  ] as const)(
    'in a call, choosing a %s that is off only remembers it; turned on, it opens the chosen one',
    async (kind, set) => {
      // Never opened (an answered call's camera; a reloaded page whose microphone was off).
      await media.prepare({ cameraOn: false, microphoneOn: false });
      media.join();
      media.port.connect({ url: URL_A, token: TOKEN });
      library.room.joined();
      await vi.advanceTimersByTimeAsync(0);
      await media.chooseDevice(kind, 'usb');
      await vi.advanceTimersByTimeAsync(PUBLISH_CHECK_MS);
      expect(library.tracks).toEqual([]);
      expect(library.room.localParticipant.published).toEqual([]);
      await media[set](true);
      const [track] = library.tracks;
      expect(track?.deviceId).toBe('usb');
      expect(library.room.localParticipant.published).toEqual([[track, kind]]);
      // Used, then switched off: the choice captures nothing until it is on again.
      await media[set](false);
      await media.chooseDevice(kind, 'other');
      expect(track).toMatchObject({ isMuted: true, restarts: [] });
      await media[set](true);
      expect(track).toMatchObject({ isMuted: false, deviceId: 'other', restarts: ['other'] });
      expect(library.tracks).toHaveLength(1);
    },
  );

  test('a device chosen while the kind is being turned on is the one that opens, and the only one published', async () => {
    await media.prepare({ cameraOn: false });
    media.join();
    media.port.connect({ url: URL_A, token: TOKEN });
    library.room.joined();
    await vi.advanceTimersByTimeAsync(0);
    const finish: (() => void)[] = [];
    const open = library.createCamera.bind(library);
    library.createCamera = (id) =>
      new Promise((resolve) => {
        finish.push(() => void open(id).then(resolve));
      });
    const on = media.setCamera(true);
    await media.chooseDevice('camera', 'usb');
    finish[0]?.();
    await vi.advanceTimersByTimeAsync(0);
    finish[1]?.();
    await on;
    const [, first, second] = library.tracks;
    expect(first?.stopped).toBe(true);
    expect(second).toMatchObject({ deviceId: 'usb', stopped: false });
    const cameras = library.room.localParticipant.published.filter(([, s]) => s === 'camera');
    expect(cameras).toEqual([[second, 'camera']]);

    // The same while a camera switched off is turned on again.
    await media.setCamera(false);
    const track = second;
    if (track === undefined) throw new Error('no camera');
    const unmute = track.unmute.bind(track);
    let go: (() => void) | undefined;
    track.unmute = async () => {
      await new Promise<void>((resolve) => (go = resolve));
      return await unmute();
    };
    const again = media.setCamera(true);
    await media.chooseDevice('camera', 'third');
    library.createCamera = open;
    await vi.advanceTimersByTimeAsync(0);
    go?.();
    await again;
    expect(track).toMatchObject({ isMuted: false, deviceId: 'third' });
  });

  test('on the check, choosing a camera opens its preview, published only by Join', async () => {
    await media.prepare({ cameraOn: false, microphoneOn: false });
    media.port.connect({ url: URL_A, token: TOKEN });
    library.room.joined();
    await vi.advanceTimersByTimeAsync(0);
    await media.chooseDevice('camera', 'usb');
    expect(library.tracks.map((t) => t.deviceId)).toEqual(['usb']);
    expect(media.getSnapshot().self.cameraOn).toBe(true);
    expect(library.room.localParticipant.published).toEqual([]);
  });

  test('dispose releases every track, also one still opening', async () => {
    let finish: (() => void) | undefined;
    const slow = library.createMicrophone.bind(library);
    library.createMicrophone = (id) =>
      new Promise((resolve) => {
        finish = () => void slow(id).then(resolve);
      });
    const preparing = media.prepare({ cameraOn: false });
    media.dispose();
    finish?.();
    await preparing;
    expect(library.tracks.map((t) => t.stopped)).toEqual([true]);
  });
});
