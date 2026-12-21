// The helpers of the real call flows (D1-D10, flows.md, m5-e2e-calls): the people, the call's
// window and ring, what the server holds, what the page's own WebRTC statistics say (audio heard,
// video decoded, the codec in use), and the media server's restart. Kept apart from the shared rig
// files; the meetings' flows have their own.
import { spawn } from 'node:child_process';
import { createHash, createHmac } from 'node:crypto';
import { closeSync, createReadStream, openSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import type { Locator, Page } from '@playwright/test';
import { LIVEKIT_VARIABLE, nonLoopbackSockets } from '../rig/media.ts';
import {
  isAlive,
  killNode,
  MEDIA_LIVEKIT_FOLDER,
  readState,
  updateState,
} from '../rig/run-state.ts';
import { expect } from './fixtures.ts';
import type { Person, PersonOptions } from './fixtures.ts';
import type { Texts } from './text.ts';

/**
 * The people of these flows (91-110 and 131-138; the meetings' flows have 111-130): each flow its
 * own, so a flow can run alone and sees no other flow's calls.
 */
export const PEOPLE_CALLS_REAL = {
  /** D1: the caller and the one whose ring is declined, cancelled and not answered. */
  ringEnds: [91, 92],
  /** D2: the caller and the one with two devices. */
  secondDevice: [93, 94],
  /** D3: the one who rings the group, the one who answers, the one who joins from the band. */
  group: [95, 96, 97],
  /** D4: inside a call (toggles, devices, the length, a reload, RED). */
  inCall: [98, 99],
  /** D5: a second tab while the first is in a call. */
  secondTab: [100, 101],
  /** D6: the media server restarts in a 1:1 call. */
  restart: [102, 103],
  /** D7: the media server restarts in a group call; one never returns, the others hang up. */
  restartGroup: [104, 105, 106],
  /** D8: the media server restarts and nobody returns. */
  restartNobody: [107, 108],
  /** D9: the band and the list in a real browser. */
  band: [109, 110],
  /** D10 (m5-calls-media-gone): the one who stays and the one cut off who comes back in time. */
  reconnect: [131, 132],
  /** D10: the one who stays and the one cut off who stays away. */
  reconnectGone: [133, 134],
  /** D11 (m5-e2e-api-restart): the node stops in order and starts again under a 1:1 call. */
  nodeRestart: [135, 136],
  /** D11: the node is killed and starts again under a 1:1 call. */
  nodeKill: [137, 138],
} as const;

/** A real join's first steps take seconds on a shared machine: wait long, fail only when it never comes. */
export const MEDIA_WAIT = 45_000;

export interface CallParticipantJson {
  readonly userId: string;
  readonly state: string;
  readonly role?: string;
}

export interface CallJson {
  readonly id: string;
  readonly state: string;
  readonly kind?: string;
  readonly outcome?: string;
  readonly startedAt?: string;
  readonly answeredAt?: string;
  readonly endedAt?: string;
  readonly participants?: readonly CallParticipantJson[];
}

/** The call as the server holds it, and the server's time of the answer. */
export async function serverCall(
  person: Person,
  callId: string,
): Promise<{ call: CallJson; serverTime: string }> {
  return person.api.get<{ call: CallJson; serverTime: string }>(`/api/v1/calls/${callId}`);
}

/** A participant's state in the server's call (`CALL_PARTICIPANT_STATE_JOINED`, ...). */
export function seatOf(call: CallJson, userId: string): string | undefined {
  return call.participants?.find((participant) => participant.userId === userId)?.state;
}

/** The call window (`section`, named after the call). */
export function callWindow(page: Page, t: Texts, name: string): Locator {
  return page.getByRole('region', { name: t.callRoom('windowLabel', { name }) });
}

/**
 * A sentence of the calls' own region (the out note of a call window, "answered on another
 * device"), not the live announcer's copy of it.
 */
export function callNote(page: Page, t: Texts, text: string): Locator {
  return page
    .getByRole('region', { name: t.calls('callsRegion') })
    .getByText(text, { exact: true });
}

/** The ring box of a call from `caller` (a dialog named by the caller). */
export function ringBox(page: Page, caller: string): Locator {
  return page.getByRole('dialog', { name: caller });
}

/** The call card of `callId` in the open conversation's timeline. */
export function callCard(page: Page, callId: string): Locator {
  return page.locator(`[data-call-card="${callId}"]`);
}

/** The card's own line ("Arama, 12 sn"), without the "call back" button beside it. */
export function cardLine(page: Page, callId: string): Locator {
  return callCard(page, callId).locator('> span').first();
}

/** The "live, join" band above the open conversation's timeline. */
export function band(page: Page): Locator {
  return page.locator('[data-call-band]');
}

/**
 * Presses the conversation header's "call" and returns the call's id from the start's answer
 * (the request the page itself sent).
 */
export async function startCall(page: Page, t: Texts, conversationId: string): Promise<string> {
  const started = page.waitForResponse(
    (response) =>
      response.request().method() === 'POST' &&
      new URL(response.url()).pathname === `/api/v1/conversations/${conversationId}/calls`,
  );
  // Exact: in English "Call" is also the start of a call card's "Call back".
  await page.getByRole('button', { name: t.calls('startCall'), exact: true }).click();
  const response = await started;
  expect(response.status(), 'the start is accepted').toBeLessThan(300);
  return ((await response.json()) as { call: { id: string } }).call.id;
}

/** Turns the camera on in a call window (a rung call joins with it off) and waits for it. */
export async function cameraOn(window: Locator, t: Texts): Promise<void> {
  const camera = window.getByRole('button', { name: t.callKit('camera'), exact: true });
  await expect(camera).toHaveAttribute('aria-pressed', 'false', { timeout: MEDIA_WAIT });
  await camera.click();
  await expect(camera).toHaveAttribute('aria-pressed', 'true', { timeout: MEDIA_WAIT });
}

// ---- what the page decodes and hears ---------------------------------------------------------

/**
 * Frames the page has decoded and shown so far for `identity`'s video (the remote tile's own
 * element, `data-call-video`), and its width: what `getVideoPlaybackQuality` counts.
 */
export function videoFrames(
  page: Page,
  identity: string,
): Promise<{ frames: number; width: number } | null> {
  return page.evaluate((key) => {
    const video = document.querySelector<HTMLVideoElement>(`video[data-call-video="${key}"]`);
    if (video === null) return null;
    return { frames: video.getVideoPlaybackQuality().totalVideoFrames, width: video.videoWidth };
  }, identity);
}

/** Waits until `viewer`'s page decodes `sender`'s video: frames keep coming, with a real size. */
export async function decodes(viewer: Person, sender: Person, timeout = MEDIA_WAIT): Promise<void> {
  let first = 0;
  await expect
    .poll(
      async () => {
        const seen = await videoFrames(viewer.page, sender.userId);
        if (seen === null || seen.width === 0) return 0;
        first = seen.frames;
        return seen.frames;
      },
      { timeout, message: `${viewer.displayName} decodes ${sender.displayName}'s video` },
    )
    .toBeGreaterThan(0);
  // Still flowing a moment later: a frozen first frame would not count up.
  await expect
    .poll(async () => (await videoFrames(viewer.page, sender.userId))?.frames ?? 0, {
      timeout,
      message: `${viewer.displayName} keeps decoding ${sender.displayName}'s video`,
    })
    .toBeGreaterThan(first + 10);
}

/**
 * Keeps every `RTCPeerConnection` the page makes in `window.__yankiE2ePeers`, so a flow can read
 * the page's own WebRTC statistics (the library keeps its connections to itself). Installed for
 * the person's context, then the page is reloaded so the app's first connection is kept too.
 * Nothing is changed: the constructor is the browser's, only remembered.
 */
export async function watchPeers(person: Person): Promise<void> {
  await person.context.addInitScript(() => {
    const native = window.RTCPeerConnection as typeof RTCPeerConnection | undefined;
    const kept = window as unknown as { __yankiE2ePeers?: RTCPeerConnection[] };
    if (native === undefined || kept.__yankiE2ePeers !== undefined) return;
    const peers: RTCPeerConnection[] = [];
    kept.__yankiE2ePeers = peers;
    window.RTCPeerConnection = new Proxy(native, {
      construct(target, args: unknown[], newTarget: unknown) {
        const peer = Reflect.construct(
          target,
          args,
          newTarget as NewableFunction,
        ) as RTCPeerConnection;
        peers.push(peer);
        return peer;
      },
    });
  });
  await person.page.reload();
}

/** One reading of the page's WebRTC statistics, summed over its open peer connections. */
export interface MediaReading {
  /** Inbound audio: packets, and the summed energy of what was received (rises only with sound). */
  readonly audioPackets: number;
  readonly audioEnergy: number;
  /** Inbound video frames decoded. */
  readonly videoFrames: number;
  /** The codecs of the inbound and outbound audio streams now (`audio/opus`, `audio/red`). */
  readonly audioInCodecs: readonly string[];
  readonly audioOutCodecs: readonly string[];
  /**
   * The section of the microphone being sent (its transceiver sends a live track): its codecs in
   * the order of the offer and of the answer (`opus`, `red`, ...; the first of the answer is the
   * one the sender is told to use), and the payload type the sender's statistics report (Chromium
   * reports the primary codec's even when it wraps it in RED, so this alone does not say whether
   * RED is sent). The payload bytes and packets sent so far: RED carries the previous frame again
   * in every packet, so it shows as about twice the payload per packet of plain Opus.
   */
  readonly microphone: {
    readonly offer: readonly string[];
    readonly answer: readonly string[];
    readonly sentPayloadType: number | null;
    readonly bytesSent: number;
    readonly packetsSent: number;
  } | null;
}

/** Reads the statistics of the page's peer connections (`watchPeers` first). */
export function mediaReading(page: Page): Promise<MediaReading> {
  return page.evaluate(async () => {
    const peers =
      (window as unknown as { __yankiE2ePeers?: RTCPeerConnection[] }).__yankiE2ePeers ?? [];
    let audioPackets = 0;
    let audioEnergy = 0;
    let videoFrames = 0;
    const audioIn = new Set<string>();
    const audioOut = new Set<string>();
    let microphone: MediaReading['microphone'] = null;
    /** The codecs of the section `mid` of `sdp`, in the order of its `m=` line. */
    const sectionCodecs = (sdp: string | undefined, mid: string): string[] => {
      for (const section of (sdp ?? '').split(/\r?\n(?=m=)/)) {
        const lines = section.split(/\r?\n/);
        if (!lines.includes(`a=mid:${mid}`)) continue;
        const names = new Map<string, string>();
        for (const line of lines) {
          const match = /^a=rtpmap:(\d+) ([^/]+)/.exec(line);
          if (match?.[1] !== undefined && match[2] !== undefined)
            names.set(match[1], match[2].toLowerCase());
        }
        return (lines[0] ?? '')
          .split(' ')
          .slice(3)
          .map((type) => names.get(type) ?? type);
      }
      return [];
    };
    for (const peer of peers) {
      if (peer.connectionState === 'closed') continue;
      const sending = peer
        .getTransceivers()
        .find(
          (transceiver) =>
            transceiver.sender.track?.kind === 'audio' &&
            transceiver.sender.track.readyState === 'live' &&
            transceiver.mid !== null,
        );
      const localIsOffer = peer.localDescription?.type === 'offer';
      const offer = localIsOffer ? peer.localDescription : peer.remoteDescription;
      const answer = localIsOffer ? peer.remoteDescription : peer.localDescription;
      const stats = await peer.getStats();
      const byId = new Map<string, Record<string, unknown>>();
      stats.forEach((entry: Record<string, unknown>) => byId.set(String(entry.id), entry));
      stats.forEach((entry: Record<string, unknown>) => {
        const codec = byId.get(String(entry.codecId));
        const mime = typeof codec?.mimeType === 'string' ? codec.mimeType.toLowerCase() : '';
        if (entry.type === 'inbound-rtp' && entry.kind === 'audio') {
          audioPackets += Number(entry.packetsReceived ?? 0);
          audioEnergy += Number(entry.totalAudioEnergy ?? 0);
          if (mime !== '') audioIn.add(mime);
        } else if (entry.type === 'inbound-rtp' && entry.kind === 'video') {
          videoFrames += Number(entry.framesDecoded ?? 0);
        } else if (entry.type === 'outbound-rtp' && entry.kind === 'audio') {
          if (mime !== '') audioOut.add(mime);
          if (sending?.mid !== null && sending?.mid !== undefined && entry.mid === sending.mid)
            microphone = {
              offer: sectionCodecs(offer?.sdp, sending.mid),
              answer: sectionCodecs(answer?.sdp, sending.mid),
              sentPayloadType: typeof codec?.payloadType === 'number' ? codec.payloadType : null,
              bytesSent: Number(entry.bytesSent ?? 0),
              packetsSent: Number(entry.packetsSent ?? 0),
            };
        }
      });
    }
    return {
      audioPackets,
      audioEnergy,
      videoFrames,
      audioInCodecs: [...audioIn],
      audioOutCodecs: [...audioOut],
      microphone,
    };
  });
}

type Measure = 'audioEnergy' | 'videoFrames';

/**
 * Waits until `measure` keeps rising on `page`: two readings at least `spanMs` apart differ by more
 * than `by` (sound heard; frames decoded).
 */
export async function keepsRising(
  page: Page,
  measure: Measure,
  by: number,
  message: string,
  { spanMs = 1_500, timeout = MEDIA_WAIT } = {},
): Promise<void> {
  const seen: { at: number; value: number }[] = [];
  await expect
    .poll(
      async () => {
        const value = (await mediaReading(page))[measure];
        const at = Date.now();
        seen.push({ at, value });
        const earlier = seen.filter((reading) => at - reading.at >= spanMs).at(-1);
        return earlier === undefined ? 0 : value - earlier.value;
      },
      { timeout, message, intervals: [250] },
    )
    .toBeGreaterThan(by);
}

/**
 * Waits until `measure` stands still on `page`: two readings at least `spanMs` apart differ by at
 * most `by` (silence; no frames).
 */
export async function standsStill(
  page: Page,
  measure: Measure,
  by: number,
  message: string,
  { spanMs = 2_000, timeout = MEDIA_WAIT } = {},
): Promise<void> {
  const seen: { at: number; value: number }[] = [];
  await expect
    .poll(
      async () => {
        const value = (await mediaReading(page))[measure];
        const at = Date.now();
        seen.push({ at, value });
        const earlier = seen.filter((reading) => at - reading.at >= spanMs).at(-1);
        return earlier === undefined ? Number.POSITIVE_INFINITY : value - earlier.value;
      },
      { timeout, message, intervals: [250] },
    )
    .toBeLessThanOrEqual(by);
}

/** The call's length the window shows (`m:ss` or `h:mm:ss`), in seconds; null when not shown. */
export async function shownLength(window: Locator): Promise<number | null> {
  const texts = await window.locator('header span').allTextContents();
  for (const text of texts) {
    const match = /^(?:(\d+):)?(\d+):(\d{2})$/.exec(text.trim());
    if (match !== null)
      return Number(match[1] ?? 0) * 3600 + Number(match[2]) * 60 + Number(match[3]);
  }
  return null;
}

/** A person on the node with real media, with their peer connections watched. */
export async function mediaPerson(
  person: (ordinal: number, options?: PersonOptions) => Promise<Person>,
  ordinal: number,
): Promise<Person> {
  const someone = await person(ordinal, { node: 'media' });
  await watchPeers(someone);
  return someone;
}

// ---- the media server's restart (P29, P46) --------------------------------------------------

async function sha256Of(path: string): Promise<string> {
  const hash = createHash('sha256');
  for await (const chunk of createReadStream(path)) hash.update(chunk as Buffer);
  return hash.digest('hex');
}

/** LiveKit's HTTP address and the run's key pair (rig/media.ts writes them for the run). */
function liveKitKeys(runDir: string): { url: string; apiKey: string; secret: string } {
  return JSON.parse(
    readFileSync(join(runDir, MEDIA_LIVEKIT_FOLDER, 'room-service.json'), 'utf8'),
  ) as { url: string; apiKey: string; secret: string };
}

/**
 * Stops the run's LiveKit (the rig's own child process, by the id the run's state holds: nothing
 * else is touched) as a crash or a killed service would, and returns when it is gone.
 */
export async function stopLiveKit(runDir: string): Promise<void> {
  const pid = readState(runDir)?.liveKitPid;
  if (pid === undefined) throw new Error('the run has no LiveKit');
  await killNode(pid, 'livekit-server.exe');
  if (isAlive(pid)) throw new Error('LiveKit did not stop');
}

/**
 * Starts the run's LiveKit again as the rig started it (rig/media.ts): the same verified binary
 * (its digest checked again), the same configuration and ports (all on 127.0.0.1), the same key
 * in its environment, its output appended to the run's log. Returns when it answers over HTTP;
 * refuses (and stops it) when it holds a socket beyond loopback. The run's state and media.json
 * name the new process, so every clean-up path stops it.
 */
export async function startLiveKitAgain(runDir: string): Promise<number> {
  const binary = process.env[LIVEKIT_VARIABLE] ?? '';
  const want = readFileSync(`${binary}.sha256`, 'utf8').trim().toLowerCase();
  if ((await sha256Of(binary)) !== want)
    throw new Error(`${LIVEKIT_VARIABLE} does not match its recorded digest`);
  const folder = join(runDir, MEDIA_LIVEKIT_FOLDER);
  const { url, apiKey, secret } = liveKitKeys(runDir);
  const env: NodeJS.ProcessEnv = {};
  for (const [key, value] of Object.entries(process.env))
    if (!key.toUpperCase().startsWith('YANKI')) env[key] = value;
  env.LIVEKIT_KEYS = `${apiKey}: ${secret}`;
  const out = openSync(join(folder, 'livekit.log'), 'a');
  const child = spawn(binary, ['--config', join(folder, 'livekit.yaml')], {
    env,
    cwd: folder,
    windowsHide: true,
    stdio: ['ignore', out, out],
  });
  closeSync(out);
  if (child.pid === undefined) throw new Error('livekit-server.exe did not start');
  const pid = child.pid;
  updateState(runDir, { liveKitPid: pid });
  const mediaFile = join(runDir, 'media.json');
  const info = JSON.parse(readFileSync(mediaFile, 'utf8')) as Record<string, unknown>;
  writeFileSync(mediaFile, JSON.stringify({ ...info, liveKitPid: pid }, null, 2));
  child.unref();
  const deadline = Date.now() + 30_000;
  for (;;) {
    if (!isAlive(pid)) throw new Error(`livekit-server.exe exited; see ${folder}`);
    try {
      const response = await fetch(`${url}/`, { signal: AbortSignal.timeout(2_000) });
      if (response.ok) break;
    } catch {
      // Not listening yet.
    }
    if (Date.now() > deadline) throw new Error('livekit-server.exe was not ready in 30 s');
    await sleep(100);
  }
  const outside = await nonLoopbackSockets(pid);
  if (outside.length > 0) {
    await killNode(pid, 'livekit-server.exe');
    throw new Error(`livekit-server.exe opened sockets beyond loopback (${outside.join(', ')})`);
  }
  return pid;
}

/**
 * The media server goes down as a crash would and comes back after `downMs` (the same process
 * setup, ports and key): returns the moment it answers again.
 */
export async function restartLiveKit(runDir: string, downMs: number): Promise<number> {
  await stopLiveKit(runDir);
  // The outage's length is the scenario's (a service restart, a longer outage), not a wait for
  // the app.
  if (downMs > 0) await sleep(downMs);
  await startLiveKitAgain(runDir);
  return Date.now();
}

/**
 * When `page` decodes video again (frames rising within a second), in ms since `from`: a page
 * whose media came back after the media server's restart.
 */
export async function backAfter(page: Page, from: number, message: string): Promise<number> {
  await keepsRising(page, 'videoFrames', 5, message, { spanMs: 1_000, timeout: 180_000 });
  return Date.now() - from;
}

/**
 * The timers LiveKit itself holds for room `name` (its room service, `ListRooms`: the room's
 * `empty_timeout` and `departure_timeout`, seconds), or null when it has no such room. Asked with
 * a short admin token of the run's key, as rig/media.ts asks for the rooms.
 */
export async function liveKitRoomTimers(
  runDir: string,
  name: string,
): Promise<{ empty: number; departure: number } | null> {
  const { url, apiKey, secret } = liveKitKeys(runDir);
  const now = Math.floor(Date.now() / 1000);
  const part = (value: unknown) => Buffer.from(JSON.stringify(value)).toString('base64url');
  const unsigned = `${part({ alg: 'HS256', typ: 'JWT' })}.${part({
    iss: apiKey,
    sub: 'e2e-rig',
    nbf: now - 5,
    exp: now + 60,
    video: { roomList: true },
  })}`;
  const token = `${unsigned}.${createHmac('sha256', secret).update(unsigned).digest('base64url')}`;
  const response = await fetch(`${url}/twirp/livekit.RoomService/ListRooms`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' },
    body: JSON.stringify({ names: [name] }),
    signal: AbortSignal.timeout(10_000),
  });
  if (!response.ok) throw new Error(`LiveKit ListRooms: ${String(response.status)}`);
  const body = (await response.json()) as {
    rooms?: { name?: string; empty_timeout?: number; departure_timeout?: number }[];
  };
  const room = body.rooms?.find((entry) => entry.name === name);
  return room === undefined
    ? null
    : { empty: room.empty_timeout ?? 0, departure: room.departure_timeout ?? 0 };
}
