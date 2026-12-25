// The long form of D11 (m5-call-experiments, m5-call-node-away): what a live 1:1 call does when the node stays away
// for up to two minutes, the time the page tries to get its signal connection back (room/reconnect.ts), and for
// longer, while LiveKit stays up (docs/pilot.md section 7). It records, second by second, what both pages, the server
// and the media server show, and then checks it:
// - away for less than the two minutes: sound and picture go on on both pages every second, neither page gives up,
//   each resumes the session it had, nobody is told anything about the other or has to press anything;
// - away for five minutes: both pages try for two minutes, give up, and return to the call by themselves.
// In both, the server holds both seats whenever it answers. It fails also when the situation was not the one it names
// (the media server not there the whole time, or the node not away). It is in no standard run and no CI job
// (rig/long.config.ts).
//
// The record (`away.json` in the test's output folder; times are ms since the stop was asked for):
// - each page's own watcher, on the page's timer: once a second the open peer connections with their states and
//   what each received so far (video frames decoded, audio packets, the audio's energy), and the frames the remote
//   tile's element showed; ten times a second the sentences and marks on screen, kept when they change;
// - the page's WebSockets to the node (the app's, the media signal's: a resume of the session or a fresh join) with
//   their ends, its questions where the call is, its navigations, and the library's own "giving up" line (only that sentence is kept);
// - once a second the call and both seats as the server holds them (no answer while it is away) and the people
//   LiveKit's own room service lists in the room.
import { copyFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import type { Page, Request } from '@playwright/test';
import { mediaSkipReason, restartMediaNode } from '../rig/media.ts';
import type { NodeAway } from '../rig/media.ts';
import { isAlive, MEDIA_LIVEKIT_FOLDER, readState } from '../rig/run-state.ts';
import { openConversation, send, startDirectChat, textsOf } from './chat.ts';
import { expect, test } from './fixtures.ts';
import type { Person, PersonOptions } from './fixtures.ts';
import {
  band,
  callWindow,
  cameraOn,
  decodes,
  MEDIA_WAIT,
  mediaPerson,
  PEOPLE_CALLS_REAL,
  ringBox,
  seatOf,
  serverCall,
  startCall,
} from './calls-real.ts';
import { isResume, liveKitParticipants } from './meetings.ts';

const skip = mediaSkipReason();
test.skip(skip !== null, skip ?? '');

/** Watched after the node's return: past the app's longest retry wait, a reconciliation pass and P48's 45 s. */
const AFTER_RETURN_MS = 120_000;

/** One open peer connection of the page. */
interface PeerSample {
  readonly peer: number;
  readonly state: string;
  readonly frames: number;
  readonly packets: number;
  readonly energy: number;
}

/** What one page's watcher kept (`Date.now()` times). */
interface PageRecord {
  readonly samples: { at: number; tileFrames: number | null; peers: PeerSample[] }[];
  readonly shown: { at: number; texts: string[] }[];
}

/** One media signal or app connection the page tried. */
interface Attempt {
  readonly kind: 'app' | 'resume' | 'join';
  readonly openedAt: number;
  firstFrameAt?: number;
  closedAt?: number;
}

/** One "where is my call" of the page (the entry's `locate`); no status: no answer. */
interface Asked {
  readonly at: number;
  endedAt?: number;
  status?: number;
}

/** Starts the page's own watcher (see the file's comment); `mediaPerson` keeps the peer connections. */
async function record(page: Page, other: string): Promise<void> {
  await page.evaluate((key) => {
    const kept = window as unknown as {
      __yankiE2ePeers?: RTCPeerConnection[];
      __yankiE2eAway?: PageRecord;
    };
    const state: PageRecord = { samples: [], shown: [] };
    kept.__yankiE2eAway = state;
    const visible = (element: Element) =>
      element.checkVisibility({ opacityProperty: true, visibilityProperty: true });
    const look = () => {
      const texts: string[] = [];
      const window_ = document.querySelector('[data-call-window]');
      texts.push(`window: ${window_?.getAttribute('data-call-window') ?? 'none'}`);
      for (const element of document.querySelectorAll('[role="status"], [role="alert"]')) {
        const text = element.textContent.trim();
        if (text !== '' && visible(element))
          texts.push(`${window_?.contains(element) === true ? 'call' : 'page'}: ${text}`);
      }
      for (const element of document.querySelectorAll('[data-call-dropped], [data-call-band]')) {
        const text = element.textContent.trim();
        const name = element.hasAttribute('data-call-band') ? 'band' : 'dropped';
        if (text !== '' && visible(element)) texts.push(`${name}: ${text}`);
      }
      for (const button of window_?.querySelectorAll('button[aria-pressed]') ?? [])
        texts.push(
          `button: ${button.getAttribute('aria-label') ?? button.textContent.trim()} ${button.getAttribute('aria-pressed') ?? ''}`,
        );
      for (const tile of window_?.querySelectorAll('[role="group"][aria-label]') ?? []) {
        const video = tile.querySelector<HTMLVideoElement>('video[data-call-video]');
        const whose =
          video?.dataset.callVideo ??
          tile.closest<HTMLElement>('[data-call-tile]')?.dataset.callTile;
        if (whose === undefined) continue;
        const marks = tile.querySelector('.yc\\:sr-only')?.textContent ?? '';
        texts.push(
          `tile: ${whose === key ? 'other' : 'self'} ${video === null ? 'no video' : visible(video) ? 'video shown' : 'video hidden'}${marks === '' ? '' : ` (${marks})`}`,
        );
      }
      const last = state.shown.at(-1);
      if (last?.texts.join('\n') !== texts.join('\n')) state.shown.push({ at: Date.now(), texts });
    };
    const read = async () => {
      const at = Date.now();
      const peers: PeerSample[] = [];
      for (const [peer, connection] of (kept.__yankiE2ePeers ?? []).entries()) {
        if (connection.connectionState === 'closed') continue;
        let frames = 0;
        let packets = 0;
        let energy = 0;
        const stats = await connection.getStats().catch(() => undefined);
        stats?.forEach((entry: Record<string, unknown>) => {
          if (entry.type !== 'inbound-rtp') return;
          if (entry.kind === 'video') frames += Number(entry.framesDecoded ?? 0);
          else {
            packets += Number(entry.packetsReceived ?? 0);
            energy += Number(entry.totalAudioEnergy ?? 0);
          }
        });
        peers.push({ peer, state: connection.connectionState, frames, packets, energy });
      }
      const video = document.querySelector<HTMLVideoElement>(`video[data-call-video="${key}"]`);
      state.samples.push({
        at,
        tileFrames: video === null ? null : video.getVideoPlaybackQuality().totalVideoFrames,
        peers,
      });
    };
    look();
    setInterval(look, 100);
    void read();
    setInterval(() => void read(), 1_000);
  }, other);
}

/** What the page's watcher kept so far; null when the page was loaded anew (the watcher is gone). */
function recorded(page: Page): Promise<PageRecord | null> {
  return page.evaluate(
    () => (window as unknown as { __yankiE2eAway?: PageRecord }).__yankiE2eAway ?? null,
  );
}

/** Watches the page from outside: its connections to the node, its loads, the library giving up. */
function outside(page: Page): {
  attempts: Attempt[];
  asked: Asked[];
  loads: number[];
  gaveUp: { at: number; line: string }[];
} {
  const seen = {
    attempts: [] as Attempt[],
    asked: [] as Asked[],
    loads: [] as number[],
    gaveUp: [] as { at: number; line: string }[],
  };
  page.on('websocket', (socket) => {
    // The address carries a token: only its path and whether it asks for a resume are read.
    const url = new URL(socket.url());
    const signal = url.pathname.startsWith('/media/');
    if (!signal && url.pathname !== '/ws') return;
    const attempt: Attempt = {
      kind: !signal ? 'app' : isResume(url) ? 'resume' : 'join',
      openedAt: Date.now(),
    };
    seen.attempts.push(attempt);
    socket.on('framereceived', () => {
      attempt.firstFrameAt ??= Date.now();
    });
    socket.on('close', () => {
      attempt.closedAt = Date.now();
    });
  });
  const asked = new Map<Request, Asked>();
  page.on('request', (request) => {
    if (!/\/calls\/[^/]+\/locate$/.test(new URL(request.url()).pathname)) return;
    const entry: Asked = { at: Date.now() };
    asked.set(request, entry);
    seen.asked.push(entry);
  });
  page.on('requestfailed', (request) => {
    const entry = asked.get(request);
    if (entry !== undefined) entry.endedAt = Date.now();
  });
  page.on('response', (response) => {
    const entry = asked.get(response.request());
    if (entry === undefined) return;
    entry.endedAt = Date.now();
    entry.status = response.status();
  });
  page.on('framenavigated', (frame) => {
    if (frame === page.mainFrame()) seen.loads.push(Date.now());
  });
  page.on('console', (message) => {
    const line = /could not recover connection after \d+ attempts, \d+ms/.exec(message.text());
    if (line !== null) seen.gaveUp.push({ at: Date.now(), line: line[0] });
  });
  return seen;
}

/**
 * Stretches the media library's retry waits: its policy multiplies each wait with 0.5 plus `Math.random()`, so a
 * page whose `Math.random` answers 2.5 waits three times the base (about 132 s in ten retries, never less). A
 * stand-in, without a change to the product, for a page with a longer retry budget: it shows whether the media
 * server keeps a session whose signal is gone that long, and whether the library then resumes it. The app's own
 * jittered waits are stretched too, so the times after the node's return are not the product's.
 */
async function stretchRetries(page: Page): Promise<void> {
  await page.evaluate(() => {
    Math.random = () => 2.5;
  });
}

/** The seconds in which `value` of the page's open peers did not rise, joined to spans (ms since `zero`). */
function still(
  samples: PageRecord['samples'],
  value: 'frames' | 'packets' | 'energy',
  zero: number,
): string[] {
  const spans: { from: number; to: number }[] = [];
  for (const [index, now] of samples.entries()) {
    const before = samples[index - 1];
    if (before === undefined) continue;
    const rose = now.peers.some(
      (peer) => peer[value] > (before.peers.find((old) => old.peer === peer.peer)?.[value] ?? 0),
    );
    if (rose) continue;
    const last = spans.at(-1);
    if (last?.to === before.at) last.to = now.at;
    else spans.push({ from: before.at, to: now.at });
  }
  return spans.map((span) => `${String(span.from - zero)}..${String(span.to - zero)}`);
}

function note(line: string): void {
  console.info(`[e2e] ${line}`);
  test.info().annotations.push({ type: 'node away', description: line });
}

async function nodeAway(
  person: (ordinal: number, options?: PersonOptions) => Promise<Person>,
  base: { runDir: string; instance: string; webDir: string },
  downMs: number,
  answers: NodeAway,
  {
    stretched = false,
    devicesOff = false,
    returnsInTime = true,
  }: { stretched?: boolean; devicesOff?: boolean; returnsInTime?: boolean } = {},
): Promise<void> {
  // D11's own people: this file never runs with the standard flows.
  const [ada, can] = await Promise.all(
    PEOPLE_CALLS_REAL.nodeRestart.map((ordinal) => mediaPerson(person, ordinal)),
  );
  if (ada === undefined || can === undefined) throw new Error('two people');
  const t = textsOf(ada);
  const conversationId = await startDirectChat(ada.page, t, can.displayName);
  await send(ada.page, t, 'Sunucu uzun süre yok olacak.');
  await openConversation(can.page, t, conversationId);
  const callId = await startCall(ada.page, t, conversationId);
  const ring = ringBox(can.page, ada.displayName);
  await expect(ring).toBeVisible({ timeout: MEDIA_WAIT });
  await ring.getByRole('button', { name: t.callKit('answer'), exact: true }).click();
  const windows = {
    ada: callWindow(ada.page, t, can.displayName),
    can: callWindow(can.page, t, ada.displayName),
  };
  for (const window of [windows.ada, windows.can]) {
    await expect(window).toBeVisible({ timeout: MEDIA_WAIT });
    await cameraOn(window, t);
  }
  await decodes(ada, can);
  await decodes(can, ada);
  // One device of each is off before the node goes: does it come back off after a fresh join?
  if (devicesOff)
    for (const [window, device] of [
      [windows.ada, 'microphone'],
      [windows.can, 'camera'],
    ] as const) {
      const button = window.getByRole('button', { name: t.callKit(device), exact: true });
      await button.click();
      await expect(button).toHaveAttribute('aria-pressed', 'false', { timeout: MEDIA_WAIT });
    }

  const liveKitPid = readState(base.runDir)?.liveKitPid;
  const seen = { ada: outside(ada.page), can: outside(can.page) };
  await record(ada.page, can.userId);
  await record(can.page, ada.userId);
  if (stretched) for (const someone of [ada, can]) await stretchRetries(someone.page);

  // The two servers' own view, once a second, each on its own: a node that is away holds up nothing.
  const server: { at: number; state: string; ada?: string; can?: string }[] = [];
  const room: { at: number; people: string[] | null }[] = [];
  let watching = true;
  const eachSecond = async (step: () => Promise<void>) => {
    while (watching) {
      const next = Date.now() + 1_000;
      await step();
      await sleep(Math.max(0, next - Date.now()));
    }
  };
  const names = new Map([
    [ada.userId, 'ada'],
    [can.userId, 'can'],
  ]);
  const watchers = [
    eachSecond(async () => {
      const at = Date.now();
      try {
        const { call } = await serverCall(ada, callId);
        const seats = { ada: seatOf(call, ada.userId), can: seatOf(call, can.userId) };
        server.push({
          at,
          state: `${call.state}${call.outcome === undefined ? '' : ` ${call.outcome}`}`,
          ...(seats.ada === undefined ? {} : { ada: seats.ada }),
          ...(seats.can === undefined ? {} : { can: seats.can }),
        });
      } catch {
        server.push({ at, state: 'no answer' });
      }
    }),
    eachSecond(async () => {
      const at = Date.now();
      try {
        const people = await liveKitParticipants(callId);
        room.push({
          at,
          people: people
            .map((one) => {
              const tracks = one.tracks.map(
                (track) => `${track.source}${track.muted ? ' off' : ''}`,
              );
              return `${names.get(one.identity) ?? '?'}: ${tracks.sort().join(', ')}`;
            })
            .sort(),
        });
      } catch {
        room.push({ at, people: null });
      }
    }),
  ];
  await sleep(3_000);

  const restart = await restartMediaNode(base, 'orderly', { downMs, answers });
  await sleep(Math.max(0, restart.readyAt + AFTER_RETURN_MS - Date.now()));
  watching = false;
  await Promise.all(watchers);

  // ---- the record ----
  const zero = restart.stopAt;
  const pages = { ada: await recorded(ada.page), can: await recorded(can.page) };
  const output = test.info().outputPath('away.json');
  writeFileSync(
    output,
    JSON.stringify(
      { downMs, answers, stretched, devicesOff, restart, callId, pages, seen, server, room },
      null,
      1,
    ),
  );
  copyFileSync(
    join(base.runDir, MEDIA_LIVEKIT_FOLDER, 'livekit.log'),
    test.info().outputPath('livekit.log'),
  );
  for (const [name, someone] of [
    ['ada', ada],
    ['can', can],
  ] as const)
    await someone.page.screenshot({ path: test.info().outputPath(`${name}-after.png`) });

  const since = (at: number | undefined) => (at === undefined ? '-' : String(at - zero));
  note(
    `node away (${answers}) ${since(restart.readyAt)} ms: exited at ${since(restart.exitedAt)}, ready at ${since(restart.readyAt)}; record ${output}`,
  );
  for (const name of ['ada', 'can'] as const) {
    const page = pages[name];
    const from = seen[name];
    note(
      `${name}: gave up ${from.gaveUp.map((g) => `${since(g.at)} "${g.line}"`).join('; ') || 'never'}; loads ${String(from.loads.length)}; ` +
        `signal tries ${from.attempts
          .filter((a) => a.kind !== 'app')
          .map((a) => `${a.kind}@${since(a.openedAt)}${a.firstFrameAt === undefined ? '' : ' ok'}`)
          .join(', ')}; ` +
        `asked where the call is ${from.asked.map((a) => `${since(a.at)}:${String(a.status ?? 'no answer')}`).join(', ')}`,
    );
    if (page === null) continue;
    note(
      `${name}: no new video in ${still(page.samples, 'frames', zero).join(', ') || 'no second'}; ` +
        `no audio packets in ${still(page.samples, 'packets', zero).join(', ') || 'no second'}; ` +
        `no sound in ${still(page.samples, 'energy', zero).join(', ') || 'no second'}`,
    );
    for (const shown of page.shown) note(`${name} ${since(shown.at)}: ${shown.texts.join(' | ')}`);
  }
  const changes = (entries: readonly { readonly at: number }[]) => {
    const text = (entry: object) => JSON.stringify({ ...entry, at: undefined });
    return entries
      .filter((entry, i) => {
        const before = entries[i - 1];
        return before === undefined || text(before) !== text(entry);
      })
      .map((entry) => `${since(entry.at)} ${text(entry)}`)
      .join('; ');
  };
  note(`server: ${changes(server)}`);
  note(`media server's room: ${changes(room)}`);

  // ---- the situation was the one named ----
  expect(isAlive(liveKitPid) && readState(base.runDir)?.liveKitPid === liveKitPid).toBe(true);
  expect(
    room.filter((entry) => entry.people === null),
    'LiveKit answered the whole time',
  ).toEqual([]);
  expect(
    server.filter(
      (entry) =>
        entry.at > restart.exitedAt &&
        entry.at < restart.exitedAt + downMs &&
        entry.state !== 'no answer',
    ),
    'the node answered nothing while it was away',
  ).toEqual([]);
  expect(restart.readyAt - restart.exitedAt).toBeGreaterThanOrEqual(downMs);

  // ---- what the call did ----
  const answered = server.filter((entry) => entry.state !== 'no answer');
  expect(answered.at(-1)?.at, 'the server answers again').toBeGreaterThan(restart.readyAt);
  for (const entry of answered)
    expect(entry, 'the server holds both seats').toMatchObject({
      state: 'CALL_STATE_ACTIVE',
      ada: 'CALL_PARTICIPANT_STATE_JOINED',
      can: 'CALL_PARTICIPANT_STATE_JOINED',
    });
  for (const name of ['ada', 'can'] as const) {
    const page = pages[name];
    const from = seen[name];
    if (page === null) throw new Error(`${name}'s page was loaded anew`);
    // What this page can receive: with the devices off, Ada's microphone and Can's camera send nothing.
    const kinds = !devicesOff
      ? (['frames', 'packets'] as const)
      : name === 'ada'
        ? (['packets'] as const)
        : (['frames'] as const);
    expect(from.loads, `${name}: the page was not loaded anew`).toEqual([]);
    expect(
      page.samples.filter(({ at }) => at > restart.stopAt && at < restart.readyAt).length,
      `${name}: the page was read about every second while the node was away`,
    ).toBeGreaterThan((restart.readyAt - restart.stopAt) / 2_000);
    const signals = from.attempts.filter(
      (attempt) => attempt.kind !== 'app' && attempt.firstFrameAt !== undefined,
    );
    if (returnsInTime) {
      expect(from.gaveUp, `${name}: never gave up`).toEqual([]);
      for (const kind of kinds)
        expect(still(page.samples, kind, zero), `${name}: ${kind} arrived every second`).toEqual(
          [],
        );
      expect(
        signals.map((attempt) => attempt.kind),
        `${name}: resumed the session it had, once`,
      ).toEqual(['resume']);
      expect(
        page.shown.flatMap((shown) => shown.texts.filter((text) => text.startsWith('dropped:'))),
        `${name}: not told that the other's connection dropped`,
      ).toEqual([]);
    } else {
      expect(from.gaveUp.length, `${name}: gave up once`).toBe(1);
      const gaveUpAfter = (from.gaveUp[0]?.at ?? 0) - zero;
      expect(gaveUpAfter, `${name}: tried for two minutes`).toBeGreaterThanOrEqual(120_000);
      expect(gaveUpAfter, `${name}: and not much longer`).toBeLessThanOrEqual(135_000);
      expect(signals.at(-1)?.kind, `${name}: joined anew`).toBe('join');
      const end = { ...page, samples: page.samples.slice(-10) };
      for (const kind of kinds)
        expect(still(end.samples, kind, zero), `${name}: ${kind} arrive again`).toEqual([]);
    }
  }

  // ---- the end, as far as the call is still there ----
  const last = (await serverCall(ada, callId)).call;
  const there = await Promise.all([windows.ada, windows.can].map((window) => window.isVisible()));
  const joinable = await Promise.all(
    [ada, can].map(async ({ page }) => (await band(page).allTextContents()).join(' ')),
  );
  note(
    `at the end: ${last.state} ${last.outcome ?? ''}; window Ada ${String(there[0])}, Can ${String(there[1])}; band Ada "${joinable[0] ?? ''}", Can "${joinable[1] ?? ''}"`,
  );
  expect(there, 'both pages still show the call').toEqual([true, true]);
  await windows.ada.getByRole('button', { name: t.callKit('leave'), exact: true }).click();
  await expect
    .poll(async () => (await serverCall(ada, callId)).call.outcome, { timeout: MEDIA_WAIT })
    .toBe('CALL_OUTCOME_COMPLETED');
}

for (const [seconds, answers] of [
  [30, 'closed'],
  [60, 'closed'],
  [120, 'closed'],
  [30, '503'],
  [60, '503'],
  [120, '503'],
  // Past the media server's own room timers (the product's rooms close two minutes after the last person left).
  [300, 'closed'],
] as const)
  test(`D11 long: the node is away for about ${String(seconds)} s (${answers}) under a 1:1 call`, async ({
    person,
    rig,
  }) => {
    test.setTimeout(900_000);
    // The node's own stop and start take about five seconds on top of the pause. The 120 s form stays about a second
    // inside the two minutes: past them a page may just have made its last try (1.1 s past: about one page in ten).
    await nodeAway(person, rig, (seconds - 6) * 1_000, answers, { returnsInTime: seconds <= 120 });
  });

test('D11 long: the node is away for about 120 s (closed) and the retries are stretched past it', async ({
  person,
  rig,
}) => {
  test.setTimeout(900_000);
  await nodeAway(person, rig, 116_000, 'closed', { stretched: true });
});

test('D11 long: the node is away for about 60 s (closed), the caller muted and the other one without a camera', async ({
  person,
  rig,
}) => {
  test.setTimeout(900_000);
  await nodeAway(person, rig, 56_000, 'closed', { devicesOff: true });
});
