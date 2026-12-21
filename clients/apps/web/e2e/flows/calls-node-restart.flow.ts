// Flow D11 (flows.md, m5-e2e-api-restart): the node restarts under a live 1:1 call (exit line 4 e of
// docs/m5-plan.md section 1.3). The rig stops its own media node and starts it again with the same database,
// folders, key ring and ports (rig/media.ts, `restartMediaNode`); LiveKit stays up. Once in order (Ctrl+C on
// the node's own console: the drain runs, then the node exits) and once killed (`taskkill /F`).
// - Media is not cut: on both pages the other side's picture keeps decoding across the whole window, from
//   before the stop until both pages are connected to the node again; no peer connection of the page leaves
//   its connected state, none is made anew, and the media server started one media session per person in the
//   call (a full reconnect would start a second).
// - Signalling reconnects by itself: both pages open the app's socket and the media signal socket to the node
//   again without a reload, and still show the call.
// - The call is still the server's: past a reconciliation pass and P48's 45 s after the node's return it is
//   still running with both seated; then Ada hangs up, Can sees the end and the card is in both timelines.
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Page, WebSocket } from '@playwright/test';
import { mediaSkipReason, restartMediaNode } from '../rig/media.ts';
import type { NodeRestart, NodeStop } from '../rig/media.ts';
import { MEDIA_LIVEKIT_FOLDER, MEDIA_NODE_FOLDER } from '../rig/run-state.ts';
import { openConversation, send, startDirectChat, textsOf, timeline } from './chat.ts';
import { expect, test } from './fixtures.ts';
import type { Person, PersonOptions } from './fixtures.ts';
import {
  callNote,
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

const skip = mediaSkipReason();
test.skip(skip !== null, skip ?? '');

/**
 * The longest pause between two decoded frames of the other side's picture that still counts as media that
 * was not cut. The media does not pass through the node (the browser and LiveKit talk over UDP on loopback),
 * so its frames keep coming at the fake camera's rate whatever the node does; a cut media session stops them
 * for seconds (a full reconnect makes new peer connections and a new session). The bound leaves room for a
 * shared machine's stall and for the media library's own work when its signal connection resumes.
 */
const MAX_FRAME_GAP_MS = 1_000;

/** How often the page looks at the picture's frame count (its own timer, not this process's). */
const SAMPLE_MS = 20;

/** How long both pages may take to reach the node again after it answers. */
const RECONNECT_WAIT = 90_000;

/** A reconciliation pass (30 s), P48's 45 s and room: from the node's return. */
const AFTER_RETURN_MS = 30_000 + 45_000 + 5_000;

type PersonOf = (ordinal: number, options?: PersonOptions) => Promise<Person>;

/** The WebSockets a page opened: the app's (`/ws`) and the media signal through the node (`/media/...`). */
interface Socket {
  readonly kind: 'app' | 'signal' | 'other';
  readonly openedAt: number;
  firstFrameAt?: number;
  closedAt?: number;
}

/** Keeps every WebSocket the page opens from now on (only its kind and moments: the address carries a token). */
function socketsOf(page: Page): Socket[] {
  const sockets: Socket[] = [];
  page.on('websocket', (socket: WebSocket) => {
    const path = new URL(socket.url()).pathname;
    const kind = path === '/ws' ? 'app' : path.startsWith('/media/') ? 'signal' : 'other';
    const entry: Socket = { kind, openedAt: Date.now() };
    sockets.push(entry);
    socket.on('framereceived', () => {
      entry.firstFrameAt ??= Date.now();
    });
    socket.on('close', () => {
      entry.closedAt = Date.now();
    });
  });
  return sockets;
}

/** When the page has a socket of `kind` opened after `since` that received a frame and is still open. */
function backAt(
  sockets: readonly Socket[],
  kind: Socket['kind'],
  since: number,
): number | undefined {
  return sockets.find(
    (socket) =>
      socket.kind === kind &&
      socket.openedAt > since &&
      socket.firstFrameAt !== undefined &&
      socket.closedAt === undefined,
  )?.firstFrameAt;
}

/** Counts the page's own navigations (a reload) from now on. */
function navigationsOf(page: Page): { count: number } {
  const seen = { count: 0 };
  page.on('framenavigated', (frame) => {
    if (frame === page.mainFrame()) seen.count += 1;
  });
  return seen;
}

/** What the page's own watcher saw (`watch`). */
interface Watched {
  /** The longest pause between two frames of the picture, and when it ended (`Date.now()`). */
  readonly maxGap: number;
  readonly maxGapEndedAt: number;
  /** Frames counted over the window. */
  readonly frames: number;
  /** Times the picture's element was replaced. */
  readonly elementChanges: number;
  /** Peer connections when the watch began, and now. */
  readonly peersAtStart: number;
  readonly peersNow: number;
  /** The connection states of the peer connections at the start (open ones). */
  readonly statesAtStart: readonly string[];
  /** Every change of a watched peer connection's state: `connection` or `ice`, the new value, when. */
  readonly changes: readonly { peer: number; kind: string; value: string; at: number }[];
}

/**
 * Starts the page's own watcher of `identity`'s picture (the remote tile's `<video data-call-video>`, the
 * frames `getVideoPlaybackQuality` counts, as `videoFrames` reads them) and of the page's peer connections
 * (`watchPeers` keeps them). It runs on the page's timer, so a pause of this process is not a pause of the
 * picture.
 */
async function watch(page: Page, identity: string): Promise<void> {
  await page.evaluate(
    ({ key, every }) => {
      const kept = window as unknown as {
        __yankiE2ePeers?: RTCPeerConnection[];
        __yankiE2eWatch?: { read: () => unknown };
      };
      const peers = kept.__yankiE2ePeers ?? [];
      const watched = peers.filter((peer) => peer.connectionState !== 'closed');
      const changes: { peer: number; kind: string; value: string; at: number }[] = [];
      watched.forEach((peer, index) => {
        peer.addEventListener('connectionstatechange', () => {
          changes.push({
            peer: index,
            kind: 'connection',
            value: peer.connectionState,
            at: Date.now(),
          });
        });
        peer.addEventListener('iceconnectionstatechange', () => {
          changes.push({
            peer: index,
            kind: 'ice',
            value: peer.iceConnectionState,
            at: Date.now(),
          });
        });
      });
      let element: HTMLVideoElement | null = null;
      let last = 0;
      let lastAt = Date.now();
      let maxGap = 0;
      let maxGapEndedAt = 0;
      let frames = 0;
      let elementChanges = 0;
      const sample = () => {
        const now = Date.now();
        const video = document.querySelector<HTMLVideoElement>(`video[data-call-video="${key}"]`);
        if (video !== element) {
          if (element !== null) elementChanges += 1;
          element = video;
          last = video?.getVideoPlaybackQuality().totalVideoFrames ?? 0;
          return;
        }
        const count = video?.getVideoPlaybackQuality().totalVideoFrames ?? 0;
        if (count > last) {
          frames += count - last;
          if (now - lastAt > maxGap) {
            maxGap = now - lastAt;
            maxGapEndedAt = now;
          }
          lastAt = now;
        }
        last = count;
      };
      sample();
      const timer = setInterval(sample, every);
      kept.__yankiE2eWatch = {
        read: () => {
          clearInterval(timer);
          sample();
          // A pause still going on when the watch ends counts too.
          const open = Date.now() - lastAt;
          return {
            maxGap: Math.max(maxGap, open),
            maxGapEndedAt: open > maxGap ? Date.now() : maxGapEndedAt,
            frames,
            elementChanges,
            peersAtStart: watched.length,
            peersNow: (kept.__yankiE2ePeers ?? []).length,
            statesAtStart: watched.map((peer) => peer.connectionState),
            changes,
          };
        },
      };
    },
    { key: identity, every: SAMPLE_MS },
  );
}

/** Ends the page's watcher and returns what it saw. */
async function watched(page: Page): Promise<Watched> {
  return page.evaluate(() => {
    const kept = window as unknown as { __yankiE2eWatch?: { read: () => unknown } };
    if (kept.__yankiE2eWatch === undefined) throw new Error('no watch on this page');
    return kept.__yankiE2eWatch.read();
  }) as Promise<Watched>;
}

/**
 * How many media sessions `identity` started in room `room` (the call), from the media server's own log: a
 * join and a full reconnect each start one; a resume does not (as D10 counts them).
 */
function sessionsOf(runDir: string, room: string, identity: string): number {
  return readFileSync(join(runDir, MEDIA_LIVEKIT_FOLDER, 'livekit.log'), 'utf8')
    .split('\n')
    .filter(
      (line) =>
        line.includes('starting RTC session') &&
        line.includes(`"room": "${room}"`) &&
        line.includes(`"participant": "${identity}"`),
    ).length;
}

/**
 * The drain's own lines in the media node's log (its folder in the run, `logs-media`) written between `from`
 * and `to`: 1012 (the realtime connections are asked to reconnect) and 5405 (the proxied media signalling
 * connections are closed), each with the number of connections it named. Only the event id, the time and
 * the count are read.
 */
function drainLines(runDir: string, from: number, to: number): { id: number; count: number }[] {
  const folder = join(runDir, `logs${MEDIA_NODE_FOLDER.slice('node'.length)}`);
  const found: { id: number; count: number }[] = [];
  for (const name of readdirSync(folder).filter((file) => file.endsWith('.log')))
    for (const line of readFileSync(join(folder, name), 'utf8').split('\n')) {
      if (!line.includes('"Id":1012') && !line.includes('"Id":5405')) continue;
      const entry = JSON.parse(line) as {
        '@t': string;
        EventId: { Id: number };
        ConnectionCount?: number;
        Count?: number;
      };
      const at = Date.parse(entry['@t']);
      if (at < from || at > to) continue;
      found.push({ id: entry.EventId.Id, count: entry.ConnectionCount ?? entry.Count ?? 0 });
    }
  return found;
}

function note(line: string): void {
  console.info(`[e2e] ${line}`);
  test.info().annotations.push({ type: 'node restart', description: line });
}

/** The whole flow for one way of stopping the node. */
async function restartUnderCall(
  person: PersonOf,
  base: { runDir: string; instance: string; webDir: string },
  ordinals: readonly [number, number],
  how: NodeStop,
): Promise<void> {
  const began = Date.now();
  const [ada, can] = await Promise.all(ordinals.map((ordinal) => mediaPerson(person, ordinal)));
  if (ada === undefined || can === undefined) throw new Error('two people');
  const t = textsOf(ada);
  const conversationId = await startDirectChat(ada.page, t, can.displayName);
  await send(ada.page, t, 'Sunucu yeniden başlayacak.');
  await openConversation(can.page, t, conversationId);
  const callId = await startCall(ada.page, t, conversationId);
  const ring = ringBox(can.page, ada.displayName);
  await expect(ring).toBeVisible({ timeout: MEDIA_WAIT });
  await ring.getByRole('button', { name: t.callKit('answer'), exact: true }).click();
  const adaWindow = callWindow(ada.page, t, can.displayName);
  const canWindow = callWindow(can.page, t, ada.displayName);
  for (const window of [adaWindow, canWindow]) {
    await expect(window).toBeVisible({ timeout: MEDIA_WAIT });
    await cameraOn(window, t);
  }
  await decodes(ada, can);
  await decodes(can, ada);

  // From here on: the pages' sockets and navigations, and their own watch of the picture and the peers.
  const sockets = { ada: socketsOf(ada.page), can: socketsOf(can.page) };
  const navigations = { ada: navigationsOf(ada.page), can: navigationsOf(can.page) };
  await watch(ada.page, can.userId);
  await watch(can.page, ada.userId);
  await ada.page.waitForTimeout(2_000);

  const restart: NodeRestart = await restartMediaNode(base, how);

  // Both pages reach the node again by themselves: the app's socket and the media signal socket, each
  // opened after the stop, answered, and still open.
  const back: Record<'ada' | 'can', { app: number; signal: number }> = {
    ada: { app: 0, signal: 0 },
    can: { app: 0, signal: 0 },
  };
  for (const who of ['ada', 'can'] as const)
    await expect
      .poll(
        () => {
          const app = backAt(sockets[who], 'app', restart.stopAt);
          const signal = backAt(sockets[who], 'signal', restart.stopAt);
          if (app !== undefined && signal !== undefined) back[who] = { app, signal };
          return app !== undefined && signal !== undefined;
        },
        {
          timeout: RECONNECT_WAIT,
          intervals: [100],
          message: `${who === 'ada' ? ada.displayName : can.displayName} reaches the node again`,
        },
      )
      .toBe(true);
  // A moment of media after both are back, inside the window.
  await ada.page.waitForTimeout(3_000);
  const seen = { ada: await watched(ada.page), can: await watched(can.page) };
  const connected = (who: 'ada' | 'can') => Math.max(back[who].app, back[who].signal);
  note(
    `D11 ${how}: node away ${String(restart.readyAt - restart.stopAt)} ms (stop ${String(restart.exitedAt - restart.stopAt)} ms, start ${String(restart.readyAt - restart.exitedAt)} ms); ` +
      `connected again after the node's return: Ada ${String(connected('ada') - restart.readyAt)} ms (app ${String(back.ada.app - restart.readyAt)}, signal ${String(back.ada.signal - restart.readyAt)}), ` +
      `Can ${String(connected('can') - restart.readyAt)} ms (app ${String(back.can.app - restart.readyAt)}, signal ${String(back.can.signal - restart.readyAt)}); ` +
      `longest frame gap: Ada ${String(seen.ada.maxGap)} ms, Can ${String(seen.can.maxGap)} ms; frames ${String(seen.ada.frames)} / ${String(seen.can.frames)}; ` +
      `peer changes: Ada ${JSON.stringify(seen.ada.changes.map((c) => `${c.kind}:${c.value}@${String(c.at - restart.stopAt)}`))}, Can ${JSON.stringify(seen.can.changes.map((c) => `${c.kind}:${c.value}@${String(c.at - restart.stopAt)}`))}`,
  );

  // The signalling did break: the sockets open before the stop were closed by it.
  for (const who of ['ada', 'can'] as const) {
    expect(
      sockets[who].some((socket) => socket.kind === 'app' && socket.openedAt > restart.stopAt),
      `${who}: a new app socket`,
    ).toBe(true);
  }

  // The stop was the one asked for: in order the node drained (both pages' app and signal connections were
  // told or closed by the drain); killed it wrote no drain.
  const drained = drainLines(base.runDir, restart.stopAt - 1_000, restart.exitedAt + 1_000);
  if (how === 'orderly') {
    // At least the two pages' connections (the node may hold others of the run).
    const most = (id: number) =>
      Math.max(0, ...drained.filter((line) => line.id === id).map((line) => line.count));
    expect(most(1012), 'the drain asked the app connections to reconnect').toBeGreaterThanOrEqual(
      2,
    );
    expect(most(5405), 'the drain closed the signal connections').toBeGreaterThanOrEqual(2);
  } else expect(drained, 'a killed node drains nothing').toEqual([]);

  // 1. Media is not cut.
  for (const who of ['ada', 'can'] as const) {
    const view = seen[who];
    expect(view.statesAtStart.length, `${who}: peer connections watched`).toBeGreaterThan(0);
    expect(view.statesAtStart.every((state) => state === 'connected')).toBe(true);
    expect(
      view.changes.filter((change) => change.kind === 'connection'),
      `${who}: no peer connection left its connected state`,
    ).toEqual([]);
    expect(view.peersNow, `${who}: no peer connection was made anew`).toBe(view.peersAtStart);
    expect(view.elementChanges, `${who}: the picture's element stayed`).toBe(0);
    expect(view.maxGap, `${who}: the longest pause between two frames`).toBeLessThanOrEqual(
      MAX_FRAME_GAP_MS,
    );
  }
  for (const someone of [ada, can])
    expect(
      sessionsOf(base.runDir, callId, someone.userId),
      `${someone.displayName}'s media sessions in the call`,
    ).toBe(1);

  // 2. Signalling reconnected by itself: no reload, the call window still there, the app not offline.
  expect(navigations.ada.count, 'Ada did not reload').toBe(0);
  expect(navigations.can.count, 'Can did not reload').toBe(0);
  for (const [someone, window] of [
    [ada, adaWindow],
    [can, canWindow],
  ] as const) {
    await expect(window).toBeVisible();
    await expect(
      someone.page.getByRole('status').filter({ hasText: t.shell('offline') }),
    ).toHaveCount(0);
  }

  // 3. Still the server's call past a reconciliation pass and P48's time after the node's return.
  await ada.page.waitForTimeout(Math.max(0, restart.readyAt + AFTER_RETURN_MS - Date.now()));
  const held = (await serverCall(ada, callId)).call;
  expect(held.state).toBe('CALL_STATE_ACTIVE');
  expect(seatOf(held, ada.userId)).toBe('CALL_PARTICIPANT_STATE_JOINED');
  expect(seatOf(held, can.userId)).toBe('CALL_PARTICIPANT_STATE_JOINED');
  await expect(adaWindow).toBeVisible();
  await expect(canWindow).toBeVisible();
  await decodes(ada, can);
  await decodes(can, ada);
  expect(sessionsOf(base.runDir, callId, ada.userId)).toBe(1);
  expect(sessionsOf(base.runDir, callId, can.userId)).toBe(1);

  // Ada hangs up: Can sees the end, the card is in both timelines, the server holds it completed.
  await adaWindow.getByRole('button', { name: t.callKit('leave'), exact: true }).click();
  await expect(adaWindow).toBeHidden({ timeout: MEDIA_WAIT });
  await expect(callNote(can.page, t, t.calls('outEnded'))).toBeVisible({ timeout: MEDIA_WAIT });
  for (const someone of [ada, can])
    await expect(timeline(someone.page, t).locator(`[data-call-card="${callId}"]`)).toBeVisible({
      timeout: MEDIA_WAIT,
    });
  const ended = (await serverCall(ada, callId)).call;
  expect(ended.state).toBe('CALL_STATE_ENDED');
  expect(ended.outcome).toBe('CALL_OUTCOME_COMPLETED');
  note(`D11 ${how}: the flow took ${String(Date.now() - began)} ms`);
}

test('D11: the node stops in order and starts again under a 1:1 call; media goes on, signalling comes back', async ({
  person,
  rig,
}) => {
  test.setTimeout(300_000);
  await restartUnderCall(person, rig, PEOPLE_CALLS_REAL.nodeRestart, 'orderly');
});

test('D11: the node is killed and starts again under a 1:1 call; media goes on, signalling comes back', async ({
  person,
  rig,
}) => {
  test.setTimeout(300_000);
  await restartUnderCall(person, rig, PEOPLE_CALLS_REAL.nodeKill, 'kill');
});
