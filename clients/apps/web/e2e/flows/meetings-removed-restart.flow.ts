// Flow E6 (flows.md, m5-audit-tests): the removed person after the media server restarted (exit line
// 5, T5). The host removes a person (E3 shows the old token refused at once: the media server's own
// revocation list). Then the run's LiveKit stops as a crash would and starts again: it has forgotten
// that list. The removed person's last token is tried again with the page's own media library:
// LiveKit takes it, and the node has the person removed within thirty seconds (its webhook or its
// reconciliation pass: the person is on the call's removed list). Two witnesses: LiveKit's own log
// since its restart (a session starts, the room service removes the person; the bound is measured
// between the two) and its participant list, read all the while. The node gives the person no new
// token (no pair reaches any page of theirs; the link is still refused with its sentence).
import { createTranslator } from '@yanki/i18n';
import { readFileSync, statSync } from 'node:fs';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import type { Page } from '@playwright/test';
import { linkMessages } from '../../src/features/calls/meeting/link/messages.ts';
import { meetingMessages } from '../../src/features/calls/meeting/messages.ts';
import { liveKitRooms, mediaSkipReason } from '../rig/media.ts';
import { liveKitLineTime } from '../rig/livekit-log.ts';
import { MEDIA_LIVEKIT_FOLDER } from '../rig/run-state.ts';
import { textsOf } from './chat.ts';
import { callNote, restartLiveKit } from './calls-real.ts';
import {
  createMeeting,
  expect,
  joinByLink,
  keepPairs,
  linkOf,
  liveKitParticipants,
  MEDIA_WAIT,
  mediaChunkPath,
  test,
} from './meetings.ts';
import type { MediaPair } from './meetings.ts';
import { PEOPLE_E } from './people.ts';

const skip = mediaSkipReason();
test.skip(skip !== null, skip ?? '');

const TITLE = 'Yeniden başlayan sunucu';
/** The clause's bound: put out again within thirty seconds. */
const OUT_AGAIN = 30_000;

/**
 * Connects `pair` with the page's own media library (the module instance the app uses) and stays
 * until the media server puts the connection out or `holdMs` passes; then disconnects. Returns
 * whether it connected and, if it was put out, after how many ms. The token is never returned.
 */
function holdPairInPage(
  page: Page,
  pair: MediaPair,
  holdMs: number,
): Promise<{
  connect: 'connected' | 'refused';
  /** The refusal's HTTP status and the library's reason, when it had them. */
  status?: number;
  reason?: string;
  outAfter?: number;
}> {
  return page.evaluate(
    async ({ chunk, url, token, hold }) => {
      interface Room {
        connect(url: string, token: string): Promise<void>;
        disconnect(stop?: boolean): Promise<void>;
        on(event: 'disconnected', listener: () => void): unknown;
      }
      const module = (await import(chunk)) as Record<string, unknown>;
      const library = Object.values(module).find(
        (value): value is { createRoom(speaker?: string): Room } =>
          typeof value === 'object' &&
          value !== null &&
          typeof (value as { createRoom?: unknown }).createRoom === 'function',
      );
      if (library === undefined) throw new Error('the media chunk exports no library');
      const room = library.createRoom();
      try {
        let out: () => void = () => undefined;
        const putOut = new Promise<void>((resolve) => {
          out = resolve;
        });
        room.on('disconnected', () => {
          out();
        });
        const joined = await room.connect(url, token).then(
          () => null,
          (error: unknown) => {
            const { status, reasonName } = (error ?? {}) as {
              status?: unknown;
              reasonName?: unknown;
            };
            return {
              connect: 'refused' as const,
              ...(typeof status === 'number' ? { status } : {}),
              ...(typeof reasonName === 'string' ? { reason: reasonName } : {}),
            };
          },
        );
        if (joined !== null) return joined;
        const connectedAt = Date.now();
        const result = await Promise.race([
          putOut.then(() => Date.now() - connectedAt),
          new Promise<null>((resolve) => {
            setTimeout(() => {
              resolve(null);
            }, hold);
          }),
        ]);
        return result === null
          ? { connect: 'connected' as const }
          : { connect: 'connected' as const, outAfter: result };
      } finally {
        await room.disconnect(true).catch(() => undefined);
      }
    },
    { chunk: mediaChunkPath(), url: pair.url, token: pair.token, hold: holdMs },
  );
}

/** The run's LiveKit log (its own folder; the restart appends to the same file). */
const liveKitLog = (runDir: string) => join(runDir, MEDIA_LIVEKIT_FOLDER, 'livekit.log');

interface Presence {
  started: number | undefined;
  removed: number | undefined;
  readonly messages: string[];
}

/**
 * What LiveKit's log says from byte `from` on about `identity`: when it first started a session for
 * them (it had taken the token), and when the room service last removed them (only the node calls
 * it) with no session started since. `messages`: every line that names them, for a failure's text.
 * From a byte, not a line number: a file that ends with a line break splits into one line more than
 * it has, and a slice from that number leaves out the next line written, which may be the session's.
 */
function presenceSince(runDir: string, from: number, identity: string): Presence {
  const presence: Presence = { started: undefined, removed: undefined, messages: [] };
  const text = readFileSync(liveKitLog(runDir)).subarray(from).toString('utf8');
  for (const line of text.split(/\r?\n/)) {
    if (!line.includes(identity)) continue;
    const message = line.split('\t')[4] ?? '';
    presence.messages.push(message);
    if (message === 'starting RTC session') {
      presence.started ??= liveKitLineTime(line);
      presence.removed = undefined;
    } else if (
      message === 'participant closing' &&
      line.includes('SERVICE_REQUEST_REMOVE_PARTICIPANT')
    )
      presence.removed = liveKitLineTime(line);
  }
  return presence;
}

/**
 * Reads LiveKit's participant list of `room` until `during` settles: for how long `identity` was
 * listed, from the first reading with them to the last (0 when a stay fell between two readings).
 */
async function listedDuring<T>(
  room: string,
  identity: string,
  during: Promise<T>,
): Promise<{ result: T; listedMs: number }> {
  const state = { settled: false };
  const settle = () => {
    state.settled = true;
  };
  during.then(settle, settle);
  let first: number | undefined;
  let listedMs = 0;
  while (!state.settled) {
    if ((await liveKitParticipants(room)).some((p) => p.identity === identity)) {
      first ??= Date.now();
      listedMs = Date.now() - first;
    }
    await sleep(100);
  }
  return { result: await during, listedMs };
}

test('a removed person whose old token works again after a media server restart is put out again', async ({
  person,
  rig,
}) => {
  test.setTimeout(300_000);
  const [hostOrdinal, removedOrdinal] = PEOPLE_E.removedRestart;
  const host = await person(hostOrdinal, { node: 'media' });
  const removed = await person(removedOrdinal, { node: 'media' });
  const t = textsOf(host);
  const tm = createTranslator(meetingMessages, host.locale);
  const tl = createTranslator(linkMessages, host.locale);
  const pairs = keepPairs(removed.page);

  const call = await createMeeting(host.api, { title: TITLE });
  const link = linkOf(new URL(host.page.url()).origin, call);
  const hostWindow = await joinByLink(host.page, t, link, TITLE);
  await joinByLink(removed.page, t, link, TITLE);
  await expect
    .poll(async () => (await liveKitParticipants(call.id)).map((p) => p.identity), {
      timeout: MEDIA_WAIT,
    })
    .toContain(removed.userId);

  // The host removes the person (confirmed once); the person reads it; LiveKit lets go of them.
  const lastPair = pairs.last();
  if (lastPair === undefined) throw new Error('the node gave the person no media pair');
  const given = pairs.count();
  await hostWindow
    .locator(`[data-call-tile="${removed.userId}"]`)
    .getByRole('button', { name: tm('tileActions', { name: removed.displayName }) })
    .click();
  await host.page
    .getByRole('menu')
    .getByRole('menuitem', { name: tm('remove') })
    .click();
  await host.page.locator('[data-meeting-remove-confirm]').click();
  await expect(callNote(removed.page, t, t.calls('outRemoved'))).toBeVisible({
    timeout: MEDIA_WAIT,
  });
  await expect
    .poll(async () => (await liveKitParticipants(call.id)).map((p) => p.identity), {
      timeout: MEDIA_WAIT,
    })
    .not.toContain(removed.userId);

  // The media server restarts (a crash, no outage beyond it) and forgets its revocation list. The
  // meeting comes back: its room is there again and the host is in it.
  await restartLiveKit(rig.runDir, 0);
  // The person has no session after the restart until the old token is tried: what the log says of
  // them from here on is the try's.
  const restarted = statSync(liveKitLog(rig.runDir)).size;
  await expect
    .poll(async () => (await liveKitRooms(rig.runDir)).includes(call.id), {
      timeout: 120_000,
      message: "the meeting's room is made again after the restart",
    })
    .toBe(true);
  await expect
    .poll(async () => (await liveKitParticipants(call.id)).map((p) => p.identity), {
      timeout: 120_000,
      message: 'the host is back in the room',
    })
    .toContain(host.userId);

  // The old token is tried again with the page's own library, in a tab whose pairs are watched too.
  // The library may see the removal as a refused join: the node is told of the session as it becomes
  // active, and may have it removed before the library's join is complete.
  const fresh = await removed.context.newPage();
  const freshPairs = keepPairs(fresh);
  await fresh.goto('/');
  const { result: held, listedMs } = await listedDuring(
    call.id,
    removed.userId,
    holdPairInPage(fresh, lastPair, OUT_AGAIN + 15_000),
  );
  await fresh.close();
  // The library may hear of the removal a moment before LiveKit writes its line.
  const presence = () => presenceSince(rig.runDir, restarted, removed.userId);
  await expect
    .poll(() => presence().removed !== undefined, { timeout: 15_000 })
    .toBe(true)
    .catch(() => undefined);
  const { started, removed: removedAt, messages } = presence();
  const outAfter =
    started === undefined || removedAt === undefined ? undefined : removedAt - started;
  console.info(
    `[e2e] E6: the old token after the restart: the page's library ${JSON.stringify(held)}; LiveKit started a session: ${String(started !== undefined)}, the node had it removed after ${String(outAfter)} ms; listed for ${String(listedMs)} ms`,
  );
  test.info().annotations.push({
    type: 'put out again',
    description: `${String(outAfter)} ms after the session started`,
  });
  const logged = `LiveKit's lines about the person: ${JSON.stringify(messages)}`;
  expect(started, `LiveKit took the old token after the restart; ${logged}`).toBeDefined();
  expect(outAfter, `the node had the person removed; ${logged}`).toBeDefined();
  expect(outAfter, 'put out within the bound').toBeLessThanOrEqual(OUT_AGAIN);
  expect(listedMs, "in LiveKit's list no longer than the bound").toBeLessThanOrEqual(OUT_AGAIN);
  expect((await liveKitParticipants(call.id)).map((p) => p.identity)).not.toContain(removed.userId);

  // No new token from us: none reached the person's page, and the link is still refused.
  await removed.page.goto(link);
  await expect(removed.page.locator('[data-meeting-link-problem]')).toHaveText(tl('linkRemoved'), {
    timeout: MEDIA_WAIT,
  });
  expect(pairs.count(), 'no new pair after the removal').toBe(given);
  expect(pairs.last()).toBe(lastPair);
  expect(freshPairs.count(), 'no pair in the new tab').toBe(0);
});
