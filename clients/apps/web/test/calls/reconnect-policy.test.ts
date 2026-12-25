// How long the media library keeps trying to get the signal back (room/reconnect.ts): the library's
// own waits first, their spread, and the two ends (the node answers the page: ten tries as before;
// it does not: 125 s since the loss).
import type { RoomOptions } from 'livekit-client';
import { expect, test, vi } from 'vitest';
import * as chunk from '../../src/features/calls/room/media.ts';
import type { MediaLibrary } from '../../src/features/calls/room/library.ts';
import { keepTrying, RETRY_FOR_MS } from '../../src/features/calls/room/reconnect.ts';

const { createCallMedia } = chunk;

const rooms = vi.hoisted(() => [] as (RoomOptions | undefined)[]);
vi.mock(import('livekit-client'), async (original) => {
  const actual = await original();
  class Room extends actual.Room {
    constructor(options?: RoomOptions) {
      super(options);
      rooms.push(options);
    }
  }
  return { ...actual, Room };
});

/** Follows one loss: each wait, until the policy gives up; a failed try costs `tryMs`. */
function follow(
  nodeAway: (elapsedMs: number) => boolean,
  random: number,
  tryMs = 0,
): { waits: number[]; endedAt: number } {
  let elapsedMs = 0;
  const policy = keepTrying(
    () => nodeAway(elapsedMs),
    () => random,
  );
  const waits: number[] = [];
  for (let retryCount = 0; ; retryCount += 1) {
    const wait = policy.nextRetryDelayInMs({ retryCount, elapsedMs });
    if (wait === null) return { waits, endedAt: elapsedMs };
    waits.push(wait);
    elapsedMs += wait + tryMs;
  }
}

const TEN = [250, 300, 1_200, 2_700, 4_800, 7_000, 7_000, 7_000, 7_000, 7_000];

test('the node answers the page: the ten tries of the library, no more', () => {
  expect(follow(() => false, 0.5)).toEqual({ waits: TEN, endedAt: 44_250 });
  // A dead media node behind it: two refused connects of about 2 s in every try.
  expect(follow(() => false, 0.5, 4_100).endedAt).toBe(85_250);
});

test('the node is away: the same ten, then one about every 7 s until 125 s have passed', () => {
  const { waits, endedAt } = follow(() => true, 0.5);
  expect(waits.slice(0, 10)).toEqual(TEN);
  expect(new Set(waits.slice(10))).toEqual(new Set([7_000]));
  expect(endedAt - 7_000).toBeLessThan(RETRY_FOR_MS);
  expect(endedAt).toBeGreaterThanOrEqual(RETRY_FOR_MS);
});

test.each([
  [0, [0, 150, 600, 1_350, 2_400, 3_500]],
  [1, [500, 450, 1_800, 4_050, 7_200, 10_500]],
])('the spread is half of each wait either way (random %d)', (random, first) => {
  const { waits, endedAt } = follow(() => true, random);
  expect(waits.slice(0, 6)).toEqual(first);
  expect(new Set(waits.slice(5))).toEqual(new Set([first[5]]));
  expect(endedAt).toBeGreaterThanOrEqual(RETRY_FOR_MS);
  expect(endedAt).toBeLessThan(RETRY_FOR_MS + 10_500);
});

test('a node that came back after the ten tries is tried once more, not until the end', () => {
  // Back at 60 s: the wait under way ends, the try at 65.25 s fails, the one after it is the last.
  expect(follow((elapsedMs) => elapsedMs < 60_000, 0.5).endedAt).toBe(72_250);
});

test("the call's room gets the policy, with the page's own view of the node", () => {
  let away = true;
  const media = createCallMedia({
    nodeAway: () => away,
    signal: () => undefined,
    classify: () => Promise.resolve('failed'),
    audio: { add: () => undefined, remove: () => undefined },
  });
  media.port.connect({ url: 'ws://127.0.0.1:9', token: 'none' });
  media.dispose();
  const policy = rooms[0]?.reconnectPolicy;
  const eleventh = { retryCount: 10, elapsedMs: 50_000 };
  expect(policy?.nextRetryDelayInMs(eleventh)).toBeGreaterThan(0);
  away = false;
  expect(policy?.nextRetryDelayInMs(eleventh)).toBeGreaterThan(0);
  expect(policy?.nextRetryDelayInMs(eleventh)).toBeNull();
});

test('the chunk exports one library, found by its functions, whose rooms try ten times and no more', () => {
  // The flows look for it like this in the built chunk (`pageLibrary`, e2e/flows/meetings.ts).
  const libraries = Object.values<unknown>(chunk).filter(
    (value) =>
      typeof value === 'object' &&
      value !== null &&
      typeof (value as Partial<MediaLibrary>).createRoom === 'function' &&
      typeof (value as Partial<MediaLibrary>).createMicrophone === 'function',
  );
  expect(libraries).toEqual([chunk.livekitLibrary]);
  chunk.livekitLibrary.createRoom(undefined);
  const policy = rooms.at(-1)?.reconnectPolicy;
  expect(policy?.nextRetryDelayInMs({ retryCount: 9, elapsedMs: 40_000 })).toBeGreaterThan(0);
  expect(policy?.nextRetryDelayInMs({ retryCount: 10, elapsedMs: 50_000 })).toBeNull();
});
