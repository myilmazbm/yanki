// Flow E6 (flows.md, m5-audit-tests): the removed person after the media server restarted (exit line
// 5, T5). The host removes a person (E3 shows the old token refused at once: the media server's own
// revocation list). Then the run's LiveKit stops as a crash would and starts again: it has forgotten
// that list. The removed person's last token is tried again with the page's own media library:
// LiveKit takes it (its own log: it starts a session), and the node has the session removed
// within thirty seconds of that (its webhook or its reconciliation pass: the person is on the
// call's removed list; measured from LiveKit's log). The node gives the person no new token (no
// pair reaches their page; the link is still refused with its sentence).
import { createTranslator } from '@yanki/i18n';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Page } from '@playwright/test';
import { linkMessages } from '../../src/features/calls/meeting/link/messages.ts';
import { meetingMessages } from '../../src/features/calls/meeting/messages.ts';
import { liveKitRooms, mediaSkipReason } from '../rig/media.ts';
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

/** The lines of the run's LiveKit log (its own folder; the restart appends to the same file). */
function liveKitLines(runDir: string): string[] {
  return readFileSync(join(runDir, MEDIA_LIVEKIT_FOLDER, 'livekit.log'), 'utf8').split(/\r?\n/);
}

/** LiveKit's time of a log line (`2026-12-21T21:09:27.473+0300`, the first field), in ms. */
function lineTime(line: string): number {
  const stamp = line.split('\t')[0] ?? '';
  return Date.parse(stamp.replace(/([+-]\d{2})(\d{2})$/, '$1:$2'));
}

/**
 * The media sessions of `identity` in `lines`: when LiveKit started each (it had taken the token)
 * and, if the node had it removed (RoomService.RemoveParticipant: the reason LiveKit logs on closing), when.
 */
function sessionsOf(
  lines: readonly string[],
  identity: string,
): { active: number; removed?: number }[] {
  const sessions: { active: number; removed?: number }[] = [];
  for (const line of lines) {
    if (!line.includes(identity)) continue;
    const message = line.split('\t')[4];
    if (message === 'starting RTC session') sessions.push({ active: lineTime(line) });
    else if (
      message === 'participant closing' &&
      line.includes('SERVICE_REQUEST_REMOVE_PARTICIPANT')
    ) {
      const last = sessions.at(-1);
      if (last !== undefined && last.removed === undefined) last.removed = lineTime(line);
    }
  }
  return sessions;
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

  // The old token is tried again with the page's own library. The media server's own log says
  // what happened to it: it took the token (the list is gone: it started a session) and the node
  // had it remove the session (RemoveParticipant), within thirty seconds of the session's start. The
  // library may see the removal as a refused join when it comes before its join is complete.
  const before = liveKitLines(rig.runDir).length;
  const fresh = await removed.newTab('/');
  const held = await holdPairInPage(fresh, lastPair, OUT_AGAIN + 15_000);
  await fresh.close();
  // LiveKit's log reaches its file a moment after the event: read until the session's end is there
  // (or the hold has passed for a session never removed).
  const afterTry = () => sessionsOf(liveKitLines(rig.runDir).slice(before), removed.userId);
  await expect
    .poll(() => afterTry().some((session) => session.removed !== undefined), {
      timeout: 15_000,
      message: "LiveKit's log shows the old token's session and its removal",
    })
    .toBe(true)
    .catch(() => undefined);
  const sessions = afterTry();
  const outIn = sessions.map((session) =>
    session.removed === undefined ? null : session.removed - session.active,
  );
  console.info(
    `[e2e] E6: the old token after the restart: the page's library ${JSON.stringify(held)}; LiveKit's sessions of the person put out after ${JSON.stringify(outIn)} ms`,
  );
  test.info().annotations.push({
    type: 'put out again',
    description: `${JSON.stringify(outIn)} ms after the session started`,
  });
  expect(sessions.length, 'LiveKit took the old token after the restart').toBeGreaterThan(0);
  for (const out of outIn) {
    expect(out, 'the node had the session removed').not.toBeNull();
    expect(out ?? Number.POSITIVE_INFINITY).toBeLessThanOrEqual(OUT_AGAIN);
  }
  expect((await liveKitParticipants(call.id)).map((p) => p.identity)).not.toContain(removed.userId);

  // No new token from us: none reached the person's page, and the link is still refused.
  await removed.page.goto(link);
  await expect(removed.page.locator('[data-meeting-link-problem]')).toHaveText(tl('linkRemoved'), {
    timeout: MEDIA_WAIT,
  });
  expect(pairs.count(), 'no new pair after the removal').toBe(given);
  expect(pairs.last()).toBe(lastPair);
});
