// The media wrapper's meeting duties (m5-web-meeting) over a fake library: only the videos on
// screen are subscribed (thirty people, three shown), a shared screen is published as a screen and
// ends with the browser's own "stop sharing", a picker closed is not a failure, a right to publish
// taken back stops the share, and a new pair carries the share to the new room.
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { createCallMediaSession } from '../../src/features/calls/room/callMedia.ts';
import type { CallMediaSession } from '../../src/features/calls/room/callMedia.ts';
import { FakeLibrary, FakeRemotePublication, FakeTrack } from './fakeMedia.ts';

const URL_A = 'wss://yanki.corp.example/media/n1';
const URL_B = 'wss://yanki.corp.example/media/n2';
const TOKEN = 'test-media-token';

let library: FakeLibrary;
let media: CallMediaSession;
let openFailures: [string, string][];

async function inCall(): Promise<void> {
  await media.prepare({ cameraOn: false });
  media.join();
  media.port.connect({ url: URL_A, token: TOKEN });
  library.room.joined();
  await vi.advanceTimersByTimeAsync(0);
}

beforeEach(() => {
  vi.useFakeTimers();
  library = new FakeLibrary();
  openFailures = [];
  media = createCallMediaSession({
    library,
    signal: () => undefined,
    classify: () => Promise.resolve('failed'),
    openFailed: (kind, error) => openFailures.push([kind, (error as Error).name]),
    audio: { add: () => undefined, remove: () => undefined },
  });
});

afterEach(() => {
  media.dispose();
  vi.useRealTimers();
});

describe('what is subscribed', () => {
  test('thirty people, three on screen: three cameras are wanted, every microphone still is', async () => {
    await inCall();
    const people = Array.from({ length: 30 }, (_, i) => `user-${String(i).padStart(2, '0')}`);
    for (const id of people) library.room.addRemote(id, true);
    // Before the grid reports, every video is wanted (the small call's way).
    const cameras = (): FakeRemotePublication[] =>
      people.map(
        (id) =>
          library.room.remoteParticipants
            .get(id)
            ?.getTrackPublication('camera') as FakeRemotePublication,
      );
    expect(cameras().filter((p) => p.isDesired)).toHaveLength(30);

    media.showVideo(['user-00', 'user-01', 'user-02']);
    expect(
      cameras()
        .filter((p) => p.isDesired)
        .map((p) => p.track),
    ).toHaveLength(3);
    expect(cameras()[0]?.isDesired).toBe(true);
    expect(cameras()[3]?.isDesired).toBe(false);
    const microphones = people.map(
      (id) =>
        library.room.remoteParticipants
          .get(id)
          ?.getTrackPublication('microphone') as FakeRemotePublication,
    );
    expect(microphones.every((p) => p.isDesired && p.asked.length === 0)).toBe(true);

    // The next page: the old three go, the new three come; nothing is asked twice.
    media.showVideo(['user-03', 'user-04', 'user-05']);
    expect(cameras().filter((p) => p.isDesired).length).toBe(3);
    expect(cameras()[0]?.asked).toEqual([false]);
    expect(cameras()[3]?.asked).toEqual([false, true]);
    expect(cameras()[29]?.asked).toEqual([false]);

    // Someone arriving later is not subscribed unless shown.
    library.room.addRemote('user-30', true);
    expect(
      (
        library.room.remoteParticipants
          .get('user-30')
          ?.getTrackPublication('camera') as FakeRemotePublication
      ).isDesired,
    ).toBe(false);
  });

  test('a shared screen is wanted only when its tile is on screen', async () => {
    await inCall();
    library.room.addRemote('user-a', true);
    const participant = library.room.remoteParticipants.get('user-a');
    const screen = new FakeRemotePublication(new FakeTrack('video'));
    participant?.publications.set('screen_share', screen);
    library.room.emit('trackPublished');
    media.showVideo(['user-a']);
    expect(screen.isDesired).toBe(false);
    media.showVideo(['user-a:screen']);
    expect(screen.isDesired).toBe(true);
    expect(media.getSnapshot().remotes[0]?.screenOn).toBe(true);
  });
});

describe('sharing a screen', () => {
  test('published as a screen; the browser’s "stop sharing" ends it', async () => {
    await inCall();
    expect(await media.setScreen(true)).toBe('shared');
    const track = library.screens[0];
    expect(media.getSnapshot().self.screenOn).toBe(true);
    expect(library.room.localParticipant.published.map(([, s]) => s)).toContain('screen_share');
    track?.end();
    expect(media.getSnapshot().self.screenOn).toBe(false);
    expect(track?.stopped).toBe(true);
    expect(library.room.localParticipant.getTrackPublication('screen_share')).toBeUndefined();
  });

  test('a picker the person closed is "cancelled", anything else "failed"; nothing is shared', async () => {
    await inCall();
    library.failNext.screen = Object.assign(new Error('Permission denied'), {
      name: 'NotAllowedError',
    });
    expect(await media.setScreen(true)).toBe('cancelled');
    expect(openFailures).toEqual([]);
    // The system refused it: no picker was closed, so the administrator is told.
    library.failNext.screen = Object.assign(new Error('Permission denied by system'), {
      name: 'NotAllowedError',
    });
    expect(await media.setScreen(true)).toBe('cancelled');
    expect(openFailures).toEqual([['screen', 'NotAllowedError']]);
    library.failNext.screen = new Error('no surface');
    expect(await media.setScreen(true)).toBe('failed');
    expect(openFailures.slice(1)).toEqual([['screen', 'Error']]);
    expect(media.getSnapshot().self.screenOn).toBe(false);
    expect(media.getSnapshot().self.screenBusy).toBe(false);
  });

  test('the right to publish taken back stops the share; without it nothing is shared', async () => {
    await inCall();
    await media.setScreen(true);
    const local = library.room.localParticipant;
    local.permissions = { canPublish: false, canSubscribe: true };
    library.room.emit('participantPermissionsChanged');
    expect(media.getSnapshot().self.screenOn).toBe(false);
    expect(library.screens[0]?.stopped).toBe(true);
    expect(await media.setScreen(true)).toBe('failed');
    expect(library.screens).toHaveLength(1);
  });

  test('a new pair carries the share to the new room', async () => {
    await inCall();
    await media.setScreen(true);
    media.port.connect({ url: URL_B, token: TOKEN });
    library.room.joined();
    await vi.advanceTimersByTimeAsync(0);
    expect(library.rooms).toHaveLength(2);
    expect(library.room.localParticipant.published.map(([, s]) => s)).toContain('screen_share');
    expect(media.getSnapshot().self.screenOn).toBe(true);
  });
});
