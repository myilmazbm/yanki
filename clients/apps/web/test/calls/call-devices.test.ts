// The call's devices (features/calls/room/devices.ts) and the media chunk's settings (media.ts):
// each refusal and failure as the sentence's kind, the remembered choice and a vanished device,
// T17's options as set, and the wrapper's names checked against the library's.
import { DisconnectReason, RoomEvent } from 'livekit-client';
import { afterEach, describe, expect, test } from 'vitest';
import { DISCONNECT_REASON } from '../../src/features/calls/room/callMedia.ts';
import {
  DEVICE_PREFS_KEY,
  deviceProblem,
  openFailure,
  presentDevice,
  readDevicePrefs,
  writeDevicePrefs,
} from '../../src/features/calls/room/devices.ts';
import {
  ROOM_EVENTS,
  ROOM_OPTIONS,
  SCREEN_PUBLISH_OPTIONS,
} from '../../src/features/calls/room/media.ts';

const named = (name: string, message = ''): Error => Object.assign(new Error(message), { name });

afterEach(() => {
  window.localStorage.clear();
});

describe('what a failed device means', () => {
  test.each([
    // the browser's permission refused (or its question dismissed)
    [named('NotAllowedError', 'Permission denied'), 'denied', false, 'denied'],
    [named('NotAllowedError', 'Permission denied'), 'prompt', false, 'denied'],
    // allowed by the browser, refused by Windows
    [named('NotAllowedError', 'Permission denied by system'), 'prompt', false, 'system'],
    [named('NotAllowedError', 'Permission denied'), 'granted', false, 'system'],
    // the desktop shell grants without a question (K6): a refusal is Windows' or the policy's
    [named('NotAllowedError', 'Permission denied'), undefined, true, 'system'],
    // another program holds it, or Windows' privacy setting (Chromium reports both alike)
    [named('NotReadableError', 'Could not start video source'), 'granted', false, 'in-use'],
    [named('AbortError'), 'granted', false, 'in-use'],
    [named('NotFoundError', 'Requested device not found'), 'granted', false, 'none'],
    [named('OverconstrainedError'), 'granted', false, 'none'],
    [named('SecurityError'), 'granted', false, 'failed'],
    ['nothing', undefined, false, 'failed'],
  ] as const)('%s (%s, shell %s) -> %s', (error, permission, shell, problem) => {
    expect(deviceProblem(error, permission, shell)).toBe(problem);
  });

  test("its report holds the device's kind and the error's name; no message, label or stack", () => {
    const report = (error: unknown): [string, string | undefined] => {
      const failure = openFailure('camera', error);
      return [String(failure), failure.stack];
    };
    expect(report(new DOMException('Webcam 4711 is busy', 'NotReadableError'))).toEqual([
      'NotReadableError: camera could not be opened',
      undefined,
    ]);
    // Not one plain word, or no error at all: not passed on.
    const unknown = ['UnknownError: camera could not be opened', undefined];
    expect(report(named('Webcam 4711'))).toEqual(unknown);
    expect(report('Webcam 4711')).toEqual(unknown);
  });
});

describe('the remembered choice', () => {
  test('ids only, per browser profile; the check is shown unless turned off', () => {
    expect(readDevicePrefs()).toEqual({ cameraOn: false, check: true });
    writeDevicePrefs({ microphone: 'mic-2', cameraOn: true });
    writeDevicePrefs({ check: false });
    expect(JSON.parse(window.localStorage.getItem(DEVICE_PREFS_KEY) ?? '')).toEqual({
      microphone: 'mic-2',
      cameraOn: true,
      check: false,
    });
    expect(readDevicePrefs()).toEqual({ microphone: 'mic-2', cameraOn: true, check: false });
  });

  test('a device that disappeared: the default is used, the choice is kept for its return', () => {
    writeDevicePrefs({ camera: 'usb-cam' });
    const devices = [{ id: 'builtin', label: 'Integrated' }];
    expect(presentDevice(devices, readDevicePrefs().camera)).toBeUndefined();
    expect(readDevicePrefs().camera).toBe('usb-cam');
    expect(presentDevice([...devices, { id: 'usb-cam', label: 'USB' }], 'usb-cam')).toBe('usb-cam');
  });

  test('a broken entry reads as the defaults', () => {
    window.localStorage.setItem(DEVICE_PREFS_KEY, '{not json');
    expect(readDevicePrefs()).toEqual({ cameraOn: false, check: true });
  });
});

describe('the media chunk', () => {
  test("T17's options as set (docs/spike-media.md §5)", () => {
    expect(ROOM_OPTIONS).toMatchObject({
      adaptiveStream: true,
      dynacast: true,
      stopLocalTrackOnUnpublish: false,
      // A page that goes tells the media server at once; the server keeps the seat 45 s (P48).
      disconnectOnPageLeave: true,
      publishDefaults: { videoCodec: 'vp8', simulcast: true, dtx: true, red: true },
    });
    expect(
      ROOM_OPTIONS.publishDefaults?.videoSimulcastLayers?.map((layer) => layer.height),
    ).toEqual([180, 360]);
    expect(ROOM_OPTIONS.videoCaptureDefaults?.resolution?.height).toBe(720);
    expect(ROOM_OPTIONS.encryption).toBeUndefined();
    expect(ROOM_OPTIONS.publishDefaults?.degradationPreference).toBeUndefined();
    expect(SCREEN_PUBLISH_OPTIONS.degradationPreference).toBe('maintain-resolution');
  });

  test("the wrapper's names are the library's", () => {
    expect(DISCONNECT_REASON).toEqual({
      clientInitiated: DisconnectReason.CLIENT_INITIATED,
      duplicateIdentity: DisconnectReason.DUPLICATE_IDENTITY,
      serverShutdown: DisconnectReason.SERVER_SHUTDOWN,
      participantRemoved: DisconnectReason.PARTICIPANT_REMOVED,
      roomDeleted: DisconnectReason.ROOM_DELETED,
    });
    expect(ROOM_EVENTS.signalReconnecting).toBe(RoomEvent.SignalReconnecting);
    expect(ROOM_EVENTS.reconnecting).toBe(RoomEvent.Reconnecting);
    expect(ROOM_EVENTS.reconnected).toBe(RoomEvent.Reconnected);
    expect(ROOM_EVENTS.disconnected).toBe(RoomEvent.Disconnected);
  });
});
