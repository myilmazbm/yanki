// Flow D10 (flows.md, m5-calls-media-gone): a 1:1 call in which one side's connection is cut all
// the way to the media, the way E2b cuts it (the app's socket, the media signal socket, HTTP and the
// page's own peer connections: the library cannot resume and makes its full reconnect, which leaves
// the old media session first). A media departure is not a leave (docs/protocol.md "Medyanın
// gitmesi ayrılış değildir", P48): the seat waits 45 s for the same seat's new media session.
// - Back within the time: the call goes on for both, media flows both ways again, and the person who
//   stayed was told in words that the other's connection dropped, and the note went when they came
//   back.
// - Away for good: the call ends as completed for both after the rule's time (the person who stayed
//   sees the end), and the page that comes back afterwards shows the call over.
// In both, the person who stays is told within a second or two of the media server closing the cut
// session (rule 4 of P48) and keeps one media session from the call's start to its end
// (m5-calls-peer-cut: the cut person's page is in a browser process of its own, `meetings.ts`).
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Page } from '@playwright/test';
import { mediaSkipReason } from '../rig/media.ts';
import { liveKitLineTime } from '../rig/livekit-log.ts';
import { MEDIA_LIVEKIT_FOLDER } from '../rig/run-state.ts';
import { openConversation, send, startDirectChat, textsOf } from './chat.ts';
import type { Person, PersonOptions } from './fixtures.ts';
import {
  callNote,
  callWindow,
  cameraOn,
  PEOPLE_CALLS_REAL,
  ringBox,
  seatOf,
  serverCall,
  startCall,
} from './calls-real.ts';
import { decodesVideo, expect, MEDIA_WAIT, test, watchMedia } from './meetings.ts';
import type { Guest, GuestOptions } from './meetings.ts';
import type { Texts } from './text.ts';

const skip = mediaSkipReason();
test.skip(skip !== null, skip ?? '');

/**
 * How long until Ada is told that a connection cut this way dropped (no leave can be sent): the
 * media server closes the cut session after about 20 s (its ICE timeout: 20.3 to 21.3 s measured,
 * LiveKit 1.14.0), posts its departure to the product, which marks the seat, and tells the other
 * people in the room in the same moment. The seat's 45 s count from that close.
 */
const GONE_FOUND_WAIT = 60_000;

/**
 * Rule 4 of P48: Ada is told within a second or two of the media server closing Ben's session.
 * Measured with the cut in a browser process of its own: the departure reaches her page 3 ms after
 * the media server's log line and the note is on screen within about 0.2 s; 2 s leaves the shared
 * machine room without letting a delay of the old kind (20 to 30 s) through.
 */
const TOLD_AFTER_CLOSE_MS = 2_000;

/** The seat's 45 s from the media server's finding (P48), a 30 s reconciliation pass, and room to spare. */
const END_WAIT = 150_000;

/** The rule's latest end after the mark: the grace, one reconciliation pass and the pass's own time. */
const GRACE_MS = 45_000;
const LATEST_AFTER_MARK_MS = GRACE_MS + 30_000 + 5_000;

/** The run's LiveKit log (the rig's own media server, in the run's folder). */
function liveKitLog(runDir: string): string {
  return readFileSync(join(runDir, MEDIA_LIVEKIT_FOLDER, 'livekit.log'), 'utf8');
}

/**
 * When the media server closed `identity`'s session as cut off, from its own log (only the line's
 * time is read): it posts the departure to the product at that moment, and the seat's mark, from
 * which P48's 45 s count, is that moment.
 */
function closedAt(runDir: string, identity: string): number | undefined {
  const log = liveKitLog(runDir);
  let found: number | undefined;
  for (const line of log.split('\n')) {
    if (
      !line.includes('participant closing') ||
      !line.includes(`"participant": "${identity}"`) ||
      !line.includes('PEER_CONNECTION_DISCONNECTED')
    )
      continue;
    // `Z` on a runner set to UTC, a numeric offset elsewhere: the rig's reader takes both.
    found = liveKitLineTime(line) ?? found;
  }
  return found;
}

/**
 * How many media sessions `identity` started in room `room` (the call), from the media server's own
 * log: a join, a full reconnect and a replaced room each start one; a resume does not.
 */
function sessionsOf(runDir: string, room: string, identity: string): number {
  return liveKitLog(runDir)
    .split('\n')
    .filter(
      (line) =>
        line.includes('starting RTC session') &&
        line.includes(`"room": "${room}"`) &&
        line.includes(`"participant": "${identity}"`),
    ).length;
}

interface Cut {
  readonly ada: Person;
  readonly ben: Guest;
  readonly t: Texts;
  readonly callId: string;
  /** When Ben's connection was cut. */
  readonly cutAt: number;
  /** How long after the cut Ada was told that Ben's connection dropped. */
  readonly toldAfter: number;
  /** When the media server closed Ben's cut session (its own log). */
  readonly closed: number;
  /** How long after that close Ada was told. */
  readonly toldAfterClose: number;
  /** What Ben's tile on Ada's page showed from the cut to the sentence (`tileHistory`). */
  readonly tile: string;
}

/** One state of the other person's tile on the page: its mark, and when its picture last moved. */
interface TileState {
  readonly at: number;
  /** `none`: no tile; `lost`: its words on screen; `poor`: its icon; else `good`. */
  readonly mark: string;
  /** What the tile says of it to a screen reader (its marks, as text). */
  readonly text: string;
  /** When the picture's frame count last rose. */
  readonly lastFrameAt: number;
}

/**
 * Keeps, from now on, every change of `identity`'s tile on `page` (looked at every 50 ms on the page's own
 * timer): the connection mark a person sees and its text. When the media server calls a connection poor or lost
 * is its own affair and only recorded; that the words of a lost one are on screen before the sentence is checked.
 */
async function watchTile(page: Page, t: Texts, identity: string): Promise<void> {
  const words = t.callKit('qualityLost');
  await page.evaluate(
    ({ key, words }) => {
      const states: TileState[] = [];
      (window as unknown as { __yankiE2eTile?: TileState[] }).__yankiE2eTile = states;
      let frames = 0;
      let lastFrameAt = 0;
      setInterval(() => {
        const video = document.querySelector<HTMLVideoElement>(`video[data-call-video="${key}"]`);
        const tile = video?.closest('[role="group"]') ?? null;
        const count = video?.getVideoPlaybackQuality().totalVideoFrames ?? 0;
        if (count > frames) lastFrameAt = Date.now();
        frames = count;
        const shown = (part: string) => {
          const element = tile?.querySelector(part);
          const box = element?.getBoundingClientRect();
          return element?.checkVisibility() === true && (box?.width ?? 0) > 1 ? element : undefined;
        };
        const mark =
          tile === null
            ? 'none'
            : shown('[data-lost-mark]')?.textContent === words
              ? 'lost'
              : shown('svg.lucide-signal-low') !== undefined
                ? 'poor'
                : 'good';
        const text = tile?.querySelector('.yc\\:sr-only')?.textContent ?? '';
        const last = states.at(-1);
        if (last?.mark !== mark || last.text !== text)
          states.push({ at: Date.now(), mark, text, lastFrameAt });
      }, 50);
    },
    { key: identity, words },
  );
}

/** What `watchTile` kept, as times since the cut. */
async function tileHistory(page: Page, cutAt: number): Promise<string> {
  const states = await page.evaluate(
    () => (window as unknown as { __yankiE2eTile?: TileState[] }).__yankiE2eTile ?? [],
  );
  expect(
    states.some(({ mark, at }) => mark === 'lost' && at >= cutAt),
    'the tile said in words that the connection was lost',
  ).toBe(true);
  return states
    .map(({ at, mark, text, lastFrameAt }) => {
      const picture = at > cutAt ? `, picture still since ${String(lastFrameAt - cutAt)} ms` : '';
      return `${mark}${text === '' ? '' : ` ("${text}")`} at ${String(at - cutAt)} ms${picture}`;
    })
    .join('; ');
}

function note(line: string): void {
  console.info(`[e2e] ${line}`);
  test.info().annotations.push({ type: 'full reconnect', description: line });
}

/**
 * Ada calls Ben, Ben answers, both cameras on and decoded both ways; then Ben's connection is cut
 * all the way and Ada is told in words that it dropped (once the media server finds his session
 * gone), while the server keeps his seat.
 */
async function callAndCut(
  person: (ordinal: number, options?: PersonOptions) => Promise<Person>,
  guest: (ordinal: number, options?: GuestOptions) => Promise<Guest>,
  ordinals: readonly [number, number],
  runDir: string,
): Promise<Cut> {
  const ada = await person(ordinals[0], { node: 'media' });
  await watchMedia(ada.context);
  const ben = await guest(ordinals[1], { cuttable: true });
  const t = textsOf(ada);
  const conversationId = await startDirectChat(ada.page, t, ben.displayName);
  await send(ada.page, t, 'Bağlantın kesilecek.');
  await openConversation(ben.page, t, conversationId);
  const callId = await startCall(ada.page, t, conversationId);
  const ring = ringBox(ben.page, ada.displayName);
  await expect(ring).toBeVisible({ timeout: MEDIA_WAIT });
  await ring.getByRole('button', { name: t.callKit('answer'), exact: true }).click();
  for (const window of [
    callWindow(ada.page, t, ben.displayName),
    callWindow(ben.page, t, ada.displayName),
  ]) {
    await expect(window).toBeVisible({ timeout: MEDIA_WAIT });
    await cameraOn(window, t);
  }
  await decodesVideo(ada.page, callId, ben.userId, { message: 'Ada decodes Ben' });
  await decodesVideo(ben.page, callId, ada.userId, { message: 'Ben decodes Ada' });

  await watchTile(ada.page, t, ben.userId);
  await ada.page.waitForTimeout(500);
  const cutAt = Date.now();
  await ben.cut();
  // Looked at every 0.1 s: the moment of the note is compared with the media server's close.
  const dropped = callWindow(ada.page, t, ben.displayName).locator('[data-call-dropped]');
  await expect
    .poll(async () => (await dropped.allTextContents()).join(''), {
      timeout: GONE_FOUND_WAIT,
      intervals: [100],
      message: "Ada is told that Ben's connection dropped",
    })
    .toBe(t.callRoom('otherDropped', { name: ben.displayName }));
  const toldAt = Date.now();
  const tile = await tileHistory(ada.page, cutAt);
  let closed: number | undefined;
  await expect
    .poll(
      () => {
        closed = closedAt(runDir, ben.userId);
        return closed;
      },
      {
        timeout: 5_000,
        message: 'the media server closed the cut session',
      },
    )
    .toBeDefined();
  const toldAfterClose = toldAt - (closed ?? 0);
  expect(toldAfterClose, "Ada is told within 2 s of the media server's close").toBeLessThanOrEqual(
    TOLD_AFTER_CLOSE_MS,
  );
  // The seat waits: still Ben's, the call goes on.
  const held = (await serverCall(ada, callId)).call;
  expect(held.state).toBe('CALL_STATE_ACTIVE');
  expect(seatOf(held, ben.userId)).toBe('CALL_PARTICIPANT_STATE_JOINED');
  return {
    ada,
    ben,
    t,
    callId,
    cutAt,
    toldAfter: toldAt - cutAt,
    closed: closed ?? 0,
    toldAfterClose,
    tile,
  };
}

test('D10: a 1:1 call whose one side is cut off and returns within the time goes on for both', async ({
  person,
  guest,
  rig,
}) => {
  test.setTimeout(300_000);
  const { ada, ben, t, callId, cutAt, toldAfter, toldAfterClose, tile } = await callAndCut(
    person,
    guest,
    PEOPLE_CALLS_REAL.reconnect,
    rig.runDir,
  );
  // Ben's connection returns: he presses nothing; his media comes back from a new session that
  // holds the same seat, both ways, and Ada's note goes.
  const restored = Date.now();
  await ben.restore();
  await decodesVideo(ada.page, callId, ben.userId, { message: 'Ada decodes Ben again' });
  await decodesVideo(ben.page, callId, ada.userId, { message: 'Ben decodes Ada again' });
  const back = Date.now() - restored;
  await expect(callWindow(ada.page, t, ben.displayName).locator('[data-call-dropped]')).toHaveCount(
    0,
    { timeout: MEDIA_WAIT },
  );
  await expect(callWindow(ben.page, t, ada.displayName)).toBeVisible();
  note(
    `D10 back: Ada told ${String(toldAfter)} ms after the cut, ${String(toldAfterClose)} ms after the media server closed the cut session; cut for ${String(restored - cutAt)} ms; media both ways ${String(back)} ms after the connection returned; Ben's tile: ${tile}`,
  );
  // Past the seat's time since the cut and a pass more: still the same call, both seated.
  await ada.page.waitForTimeout(Math.max(0, cutAt + 80_000 - Date.now()));
  const held = (await serverCall(ada, callId)).call;
  expect(held.state).toBe('CALL_STATE_ACTIVE');
  expect(seatOf(held, ada.userId)).toBe('CALL_PARTICIPANT_STATE_JOINED');
  expect(seatOf(held, ben.userId)).toBe('CALL_PARTICIPANT_STATE_JOINED');
  await decodesVideo(ada.page, callId, ben.userId, { message: 'Ada still decodes Ben' });
  // The person who stayed kept her one media session through the cut and the return.
  expect(sessionsOf(rig.runDir, callId, ada.userId), "Ada's media sessions in the call").toBe(1);
  await callWindow(ada.page, t, ben.displayName)
    .getByRole('button', { name: t.callKit('leave'), exact: true })
    .click();
  await expect
    .poll(async () => (await serverCall(ada, callId)).call.outcome, { timeout: MEDIA_WAIT })
    .toBe('CALL_OUTCOME_COMPLETED');
});

test('D10: a 1:1 call whose one side stays away ends as completed after the time, and the page that returns shows it over', async ({
  person,
  guest,
  rig,
}) => {
  test.setTimeout(420_000);
  const { ada, ben, t, callId, cutAt, toldAfter, closed, toldAfterClose, tile } = await callAndCut(
    person,
    guest,
    PEOPLE_CALLS_REAL.reconnectGone,
    rig.runDir,
  );
  // Ben stays away: after the seat's time the call ends for Ada (she sees the end) as completed.
  await expect(callNote(ada.page, t, t.calls('outEnded'))).toBeVisible({ timeout: END_WAIT });
  const endedAfter = Date.now() - cutAt;
  const held = (await serverCall(ada, callId)).call;
  expect(held.outcome).toBe('CALL_OUTCOME_COMPLETED');
  expect(seatOf(held, ben.userId)).toBe('CALL_PARTICIPANT_STATE_LEFT');
  // The seat is marked when the media server reports the session gone, the moment Ada is told:
  // the rule's floor and ceiling are measured from that report, and the end from the server's own
  // record of it.
  const endedAfterMark = Date.parse(held.endedAt ?? '') - closed;
  expect(endedAfterMark, 'not before the seat waited 45 s').toBeGreaterThanOrEqual(GRACE_MS);
  expect(endedAfterMark, 'within one pass after the 45 s').toBeLessThanOrEqual(
    LATEST_AFTER_MARK_MS,
  );
  // The person who stayed kept her one media session until the call ended.
  expect(sessionsOf(rig.runDir, callId, ada.userId), "Ada's media sessions in the call").toBe(1);

  // Ben's connection returns: his page shows the call over and does not take a seat back.
  await ben.restore();
  await expect(callNote(ben.page, t, t.calls('outEnded'))).toBeVisible({ timeout: MEDIA_WAIT });
  await expect(callWindow(ben.page, t, ada.displayName)).toHaveCount(0, { timeout: MEDIA_WAIT });
  const after = (await serverCall(ada, callId)).call;
  expect(after.outcome).toBe('CALL_OUTCOME_COMPLETED');
  expect(seatOf(after, ben.userId)).toBe('CALL_PARTICIPANT_STATE_LEFT');
  note(
    `D10 away: Ada told ${String(toldAfter)} ms after the cut, ${String(toldAfterClose)} ms after the media server closed the cut session (${String(closed - cutAt)} ms after the cut); the server ended the call ${String(endedAfterMark)} ms after that close; Ada saw the end ${String(endedAfter)} ms after the cut; Ben's tile: ${tile}`,
  );
});
