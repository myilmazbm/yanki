// The meeting flows' helpers (E1-E5, flows.md; m5-e2e-meetings): what a meeting flow needs on top
// of the rig's fixtures, kept out of the shared files.
//
// - `guest`: a seeded person whose context the flow makes itself, in the media browser or in the
//   screen-sharing browser (`SHARE_BROWSER_ARGS`), signed in or not (E1's third person opens the
//   link signed out). It carries the same guard as the fixtures' people (the production policy on
//   every document, no policy violation, no uncaught page error, no Windows sign-in challenge).
// - `watchMedia`: the statistics of the page's own peer connections (an init script keeps every
//   `RTCPeerConnection` the page makes and the stream id of each track it receives), and counts
//   of the page's `getUserMedia` / `getDisplayMedia` calls. What a page receives is judged from
//   these statistics (bytes, decoded frames, audio energy), never from an element being there.
// - `liveKitParticipants`: LiveKit's own view of a room (its room service), to tie a received
//   track to a person (the stream id starts with the participant's sid) and to see what a person
//   publishes on the media server itself.
// - `pageLibrary`: the page's own media library (the web's media chunk, the same module instance
//   the app uses) driven directly: a flow tries a token there, not through the product's interface.
//
// Tokens: a flow may hold a media token in memory to try it against the media server; it is never
// printed, never in an annotation, never in an error's text.
import { readdirSync, readFileSync } from 'node:fs';
import { gunzipSync } from 'node:zlib';
import { join } from 'node:path';
import { createHmac, randomUUID } from 'node:crypto';
import type { Browser, BrowserContext, JSHandle, Locator, Page, Response } from '@playwright/test';
import type { Locale } from '@yanki/i18n';
import { recordDevices } from '../rig/device-record.ts';
import { watchIceServers } from '../rig/ice-guard.ts';
import { MEDIA_LIVEKIT_FOLDER } from '../rig/run-state.ts';
import { readRigInfo, SESSION_COOKIE, sessionToken } from '../rig/rig-info.ts';
import { drawingArgs, expect, MEDIA_BROWSER_ARGS, serverView, test as base } from './fixtures.ts';
import type { ServerView } from './fixtures.ts';
import type { Texts } from './text.ts';
import { reportTabLocks } from './tab-lock-report.ts';

export { expect };

/** A real join's first steps take seconds on a shared machine: wait long, fail only when it never comes. */
export const MEDIA_WAIT = 45_000;

/**
 * The screen-sharing browser (docs/spike-media.md section 9): the media browser's switches and
 * Chromium's switch that accepts a capture of the calling tab without a question. Only a capture
 * that asks for the current tab (`preferCurrentTab`, which the app asks for when the flows set
 * `SHARE_THIS_TAB_KEY`) is accepted; and `watchMedia` stops anything that is not a browser tab.
 * Never the rig's first browser, never `--use-fake-ui-for-media-stream`.
 */
export const SHARE_BROWSER_ARGS = [
  ...MEDIA_BROWSER_ARGS,
  '--auto-accept-this-tab-capture',
] as const;

/** `SHARE_THIS_TAB_KEY` of `src/features/calls/room/media.ts`: screen sharing offers this tab only. */
export const SHARE_THIS_TAB_KEY = 'yanki.call.shareThisTab';

/** A seeded person in a context the flow made (`guest`). */
export interface Guest {
  readonly ordinal: number;
  readonly locale: Locale;
  readonly context: BrowserContext;
  readonly page: Page;
  /** Filled once signed in (at once unless `signedOut`). */
  userId: string;
  displayName: string;
  /** The server's view with this person's session. */
  readonly api: ServerView;
  /**
   * The person signs in (E1). There is no directory on this machine (lab-signin.md): what a
   * finished sign-in leaves is the session cookie and the app's address again, and that is what
   * this does: the cookie, then the address the sign-in page would return to.
   */
  signIn(returnTo: string): Promise<void>;
  /**
   * Cuts every connection the page has (`cuttable` guests only): the app's socket and the media
   * signal socket close abnormally and new ones fail, the browser reports itself offline and
   * HTTP fails, and the page's peer connections are closed (the offline switch does not reach
   * WebRTC: without this the media would keep flowing over UDP). With `keepPeerConnections` they
   * stay open: only the signal is lost and the media keeps flowing, the short outage the library
   * resumes from; closed, it can only make its full reconnect.
   */
  cut(options?: { readonly keepPeerConnections?: boolean }): Promise<void>;
  /** Ends the cut: the page reconnects by itself. */
  restore(): Promise<void>;
  /**
   * Media signal connections the page tried while cut off (refused): resumes of the same session
   * and fresh joins (the library's full reconnect), told apart by `isResume`.
   */
  refusedWhileCut(): { readonly resumes: number; readonly joins: number };
  /** Media signal connections the page opened after the cut ended, in the same two kinds. */
  openedAfterCut(): { readonly resumes: number; readonly joins: number };
}

export interface GuestOptions {
  readonly browser?: 'media' | 'share';
  /** The context starts without a session (the sign-in page). */
  readonly signedOut?: boolean;
  readonly locale?: Locale;
  /**
   * The app's socket and the media signal sockets go through a route the flow can cut. The guest's
   * context is then in a browser process of its own (with the switches of `browser`): a cut never
   * reaches another person's page.
   */
  readonly cuttable?: boolean;
}

interface MeetingFixtures {
  guest: (ordinal: number, options?: GuestOptions) => Promise<Guest>;
  /** The screen-sharing browser (`SHARE_BROWSER_ARGS`), launched on first use by the flow. */
  shareBrowser: () => Promise<Browser>;
}

/** The production policy's script rule (server/src/Yanki.Server/Hosting/SecurityHeaders.cs). */
const SCRIPT_RULE = "script-src 'self';";

export const test = base.extend<MeetingFixtures>({
  // Test-scoped, not worker-scoped: a worker fixture of its own would make Playwright start a
  // second worker for these flows (the media part outlives it, rig/media.ts, but a worker more is
  // a browser and a start more for nothing).
  shareBrowser: async ({ playwright, drawing }, provide) => {
    let browser: Promise<Browser> | undefined;
    await provide(
      () =>
        (browser ??= playwright.chromium.launch({
          channel: 'msedge',
          headless: true,
          args: [...SHARE_BROWSER_ARGS, ...drawingArgs(drawing)],
        })),
    );
    if (browser !== undefined) await (await browser).close();
  },
  guest: async ({ media, shareBrowser, playwright, pageGuard, drawing }, provide, testInfo) => {
    const opened: (() => Promise<void>)[] = [];
    const contexts: BrowserContext[] = [];
    await provide(async (ordinal, options = {}) => {
      const { nodeUrl } = await media.node();
      // A cuttable guest has a browser process of its own (m5-calls-peer-cut): the cut's offline
      // switch acts on one context, but in a browser process shared with other people's pages it
      // stalled their connections too (the media server's messages, their own media, their app
      // socket: up to tens of seconds), and a 1:1 call's other side then lost its media session.
      // In a process of its own the same cut leaves everyone else alone.
      const own =
        options.cuttable === true
          ? await playwright.chromium.launch({
              channel: 'msedge',
              headless: true,
              args: [
                ...(options.browser === 'share' ? SHARE_BROWSER_ARGS : MEDIA_BROWSER_ARGS),
                ...drawingArgs(drawing),
              ],
            })
          : undefined;
      // Registered at once: a setup that fails below still closes the guest's own browser.
      if (own !== undefined) opened.push(() => own.close());
      const browser =
        own ?? (options.browser === 'share' ? await shareBrowser() : await media.browser());
      const locale = options.locale ?? 'tr';
      const context = await browser.newContext({
        baseURL: nodeUrl,
        locale: locale === 'tr' ? 'tr-TR' : 'en-US',
        colorScheme: 'light',
        viewport: { width: 1280, height: 800 },
        timezoneId: 'Europe/Istanbul',
        permissions: ['camera', 'microphone'],
      });
      opened.push(() => context.close());
      contexts.push(context);
      const token = sessionToken(ordinal);
      const request = await playwright.request.newContext({
        baseURL: nodeUrl,
        extraHTTPHeaders: { Authorization: `Bearer ${token}` },
      });
      opened.push(() => request.dispose());
      // The fixtures' guard, for a context the fixtures did not make.
      await context.exposeBinding('__yankiE2eViolation', (_source, text: string) => {
        pageGuard.violations.push(text);
      });
      await context.addInitScript(() => {
        document.addEventListener('securitypolicyviolation', (event) => {
          void (
            window as unknown as { __yankiE2eViolation: (text: string) => Promise<void> }
          ).__yankiE2eViolation(`${event.effectiveDirective} ${event.blockedURI}`);
        });
      });
      await watchIceServers(context, pageGuard.iceServers);
      await recordDevices(context, `guest ${String(ordinal)}`, pageGuard.devices);
      context.on('page', (tab) => {
        tab.on('pageerror', (error) => {
          if (!pageGuard.allowed.some((pattern) => pattern.test(error.message)))
            pageGuard.pageErrors.push(error.message);
        });
        tab.on('response', (response) => {
          const sent = response.request();
          if (!sent.isNavigationRequest() || sent.frame() !== tab.mainFrame()) return;
          if (response.headers()['content-type']?.startsWith('text/html') !== true) return;
          const policy = response.headers()['content-security-policy'] ?? '';
          if (!policy.includes(SCRIPT_RULE) || policy.includes('unsafe-eval'))
            pageGuard.policyProblems.push(
              `${new URL(response.url()).pathname}: ${policy || 'no policy'}`,
            );
        });
      });
      // No Windows sign-in challenge can reach the desktop (fixtures.ts, `guard`).
      await context.route('**/api/v1/auth/negotiate', (route) => route.fulfill({ status: 401 }));
      await watchMedia(context);
      let cutOff = false;
      const refused = { resumes: 0, joins: 0 };
      const reopened = { resumes: 0, joins: 0 };
      let wasCut = false;
      const routed = new Set<{ close: () => Promise<void> }>();
      if (options.cuttable === true)
        await context.routeWebSocket(
          (url) => url.pathname === '/ws' || url.pathname.startsWith('/media/'),
          async (route) => {
            const url = new URL(route.url());
            const kind = isResume(url) ? 'resumes' : 'joins';
            if (cutOff) {
              if (url.pathname.startsWith('/media/')) refused[kind] += 1;
              await route.close({ code: 1006, reason: '' });
              return;
            }
            if (wasCut && url.pathname.startsWith('/media/')) reopened[kind] += 1;
            const server = route.connectToServer();
            route.onMessage((message) => {
              server.send(message);
            });
            server.onMessage((message) => {
              route.send(message);
            });
            const entry = {
              close: async () => {
                await server.close();
                await route.close({ code: 1006, reason: '' });
              },
            };
            // No `onClose` here: it would stop Playwright forwarding a close to the other side.
            routed.add(entry);
          },
        );
      const api = serverView(request);
      const addCookie = () =>
        context.addCookies([
          {
            name: SESSION_COOKIE,
            value: token,
            domain: new URL(nodeUrl).hostname,
            path: '/',
            httpOnly: true,
            secure: true,
            sameSite: 'Lax',
          },
        ]);
      const page = await context.newPage();
      const guest: Guest = {
        ordinal,
        locale,
        context,
        page,
        userId: '',
        displayName: '',
        api,
        async signIn(returnTo: string) {
          await addCookie();
          await who();
          await page.goto(returnTo);
        },
        async cut(how = {}) {
          if (options.cuttable !== true) throw new Error('guest was not made cuttable');
          cutOff = true;
          wasCut = true;
          await context.setOffline(true);
          for (const socket of [...routed]) await socket.close().catch(() => undefined);
          routed.clear();
          if (how.keepPeerConnections !== true) await closePeerConnections(page);
        },
        async restore() {
          cutOff = false;
          await context.setOffline(false);
        },
        refusedWhileCut: () => ({ ...refused }),
        openedAfterCut: () => ({ ...reopened }),
      };
      const who = async () => {
        const session = await api.get<{ userId: string; displayName: string }>(
          '/api/v1/auth/session',
        );
        guest.userId = session.userId;
        guest.displayName = session.displayName;
      };
      if (options.signedOut !== true) {
        await addCookie();
        await who();
        await page.goto('/');
      }
      return guest;
    });
    await reportTabLocks(testInfo, contexts);
    // Last opened first: a context closes before its own browser.
    for (const close of opened.reverse()) await close();
  },
});

/** Reads one varint of `bytes` at `at`: its value (small enough for a field key or a length) and the next offset. */
function varint(bytes: Uint8Array, at: number): [number, number] {
  let value = 0;
  let shift = 0;
  for (let i = at; i < bytes.length; i += 1) {
    const byte = bytes[i] ?? 0;
    value += (byte & 0x7f) * 2 ** shift;
    shift += 7;
    if ((byte & 0x80) === 0) return [value, i + 1];
  }
  throw new Error('a truncated protobuf varint');
}

/** The top-level fields of a protobuf message: varints by value, length-delimited by their bytes. */
function protoFields(bytes: Uint8Array): Map<number, number | Uint8Array> {
  const fields = new Map<number, number | Uint8Array>();
  let at = 0;
  while (at < bytes.length) {
    const [key, next] = varint(bytes, at);
    at = next;
    const wire = key % 8;
    const field = Math.floor(key / 8);
    if (wire === 0) {
      const [value, after] = varint(bytes, at);
      fields.set(field, value);
      at = after;
    } else if (wire === 2) {
      const [length, after] = varint(bytes, at);
      fields.set(field, bytes.subarray(after, after + length));
      at = after + length;
    } else if (wire === 1) at += 8;
    else if (wire === 5) at += 4;
    else throw new Error(`protobuf wire type ${String(wire)}`);
  }
  return fields;
}

/**
 * Whether a media signal connection resumes a session rather than joining afresh. The library
 * (livekit-client 2.x) says so in `reconnect=1` on its old path (`/rtc`) and inside the
 * `join_request` parameter on its current one (`/rtc/v1`): a `WrappedJoinRequest` (1 compression,
 * 0 none or 1 gzip; 2 the `JoinRequest`'s bytes) whose `JoinRequest` has field 7, `reconnect`. Only
 * that flag is read; nothing of the address is kept.
 */
export function isResume(url: URL): boolean {
  if (url.searchParams.get('reconnect') === '1') return true;
  const wrapped = url.searchParams.get('join_request');
  if (wrapped === null) return false;
  const outer = protoFields(Buffer.from(wrapped, 'base64url'));
  const inner = outer.get(2);
  if (!(inner instanceof Uint8Array)) return false;
  const request = outer.get(1) === 1 ? gunzipSync(inner) : inner;
  return protoFields(request).get(7) === 1;
}

// -------------------------------------------------------------------------------------------------
// The page's media, from its own statistics
// -------------------------------------------------------------------------------------------------

/** What the init script keeps in the page (`window.__yankiE2eMedia`). */
interface PageMedia {
  readonly pcs: RTCPeerConnection[];
  /** Stream id (LiveKit: `<participant sid>|<track id>`) of every received track, by track id. */
  readonly streams: Record<string, string>;
  userMedia: number;
  displayMedia: number;
  /** The video tracks of the screen captures the page made. */
  readonly display: MediaStreamTrack[];
  /** What the app wrote to the clipboard (never the machine's clipboard). */
  readonly copied: string[];
}

/**
 * Watches the media of every page of `context` (an init script, also run on the pages already
 * open): keeps the page's peer connections and the stream id of each received track; counts the
 * page's camera / microphone and screen requests; refuses a screen capture that is not a browser
 * tab (a safety net: the share browser only accepts the calling tab); and keeps what the app
 * writes to the clipboard instead of letting it reach the machine's clipboard.
 */
export async function watchMedia(context: BrowserContext): Promise<void> {
  const script = () => {
    const holder = window as unknown as { __yankiE2eMedia?: PageMedia };
    if (holder.__yankiE2eMedia !== undefined) return;
    const state: PageMedia = {
      pcs: [],
      streams: {},
      userMedia: 0,
      displayMedia: 0,
      display: [],
      copied: [],
    };
    Object.defineProperty(window, '__yankiE2eMedia', { value: state });
    const Base = window.RTCPeerConnection as typeof RTCPeerConnection | undefined;
    if (Base !== undefined) {
      class Watched extends Base {
        constructor(configuration?: RTCConfiguration) {
          super(configuration);
          state.pcs.push(this);
          this.addEventListener('track', (event: RTCTrackEvent) => {
            const stream = event.streams.at(0);
            if (stream !== undefined) state.streams[event.track.id] = stream.id;
          });
        }
      }
      window.RTCPeerConnection = Watched;
    }
    const devices = navigator.mediaDevices as MediaDevices | undefined;
    if (devices !== undefined) {
      const userMedia = devices.getUserMedia.bind(devices);
      devices.getUserMedia = (constraints) => {
        state.userMedia += 1;
        return userMedia(constraints);
      };
      const displayMedia = devices.getDisplayMedia.bind(devices);
      devices.getDisplayMedia = async (constraints) => {
        state.displayMedia += 1;
        const stream = await displayMedia(constraints);
        for (const track of stream.getVideoTracks()) {
          if (track.getSettings().displaySurface !== 'browser') {
            for (const each of stream.getTracks()) each.stop();
            throw new DOMException('only a browser tab is shared in the flows', 'NotAllowedError');
          }
          state.display.push(track);
        }
        return stream;
      };
    }
    const clipboard = navigator.clipboard as Clipboard | undefined;
    if (clipboard !== undefined)
      Object.defineProperty(clipboard, 'writeText', {
        value: (text: string) => {
          state.copied.push(text);
          return Promise.resolve();
        },
      });
  };
  await context.addInitScript(script);
  for (const page of context.pages()) await page.evaluate(script);
}

/** One received RTP stream of the page (an `inbound-rtp` statistic). */
export interface Inbound {
  readonly kind: 'audio' | 'video';
  /** LiveKit's participant sid of the sender (`''` when unknown). */
  readonly participantSid: string;
  readonly bytes: number;
  readonly packets: number;
  readonly frames: number;
  readonly width: number;
  readonly height: number;
  readonly energy: number;
}

/** The page's received streams now. */
export async function inbound(page: Page): Promise<Inbound[]> {
  return page.evaluate(async () => {
    const state = (window as unknown as { __yankiE2eMedia?: PageMedia }).__yankiE2eMedia;
    if (state === undefined) return [];
    const found: Inbound[] = [];
    for (const pc of state.pcs) {
      if (pc.connectionState === 'closed') continue;
      let report: RTCStatsReport;
      try {
        report = await pc.getStats();
      } catch {
        continue;
      }
      report.forEach((stat: Record<string, unknown>) => {
        if (stat.type !== 'inbound-rtp') return;
        const track = typeof stat.trackIdentifier === 'string' ? stat.trackIdentifier : '';
        const stream = state.streams[track] ?? '';
        const number = (key: string): number => {
          const value = stat[key];
          return typeof value === 'number' ? value : 0;
        };
        found.push({
          kind: stat.kind === 'video' ? 'video' : 'audio',
          participantSid: stream.split('|')[0] ?? '',
          bytes: number('bytesReceived'),
          packets: number('packetsReceived'),
          frames: number('framesDecoded'),
          width: number('frameWidth'),
          height: number('frameHeight'),
          energy: number('totalAudioEnergy'),
        });
      });
    }
    return found;
  });
}

/** Bytes the page has sent on its peer connections (`outbound-rtp`), by kind. */
export async function outboundBytes(page: Page): Promise<{ audio: number; video: number }> {
  return page.evaluate(async () => {
    const state = (window as unknown as { __yankiE2eMedia?: PageMedia }).__yankiE2eMedia;
    const sent = { audio: 0, video: 0 };
    if (state === undefined) return sent;
    for (const pc of state.pcs) {
      if (pc.connectionState === 'closed') continue;
      try {
        (await pc.getStats()).forEach((stat: Record<string, unknown>) => {
          if (stat.type !== 'outbound-rtp' || typeof stat.bytesSent !== 'number') return;
          if (stat.kind === 'video') sent.video += stat.bytesSent;
          else sent.audio += stat.bytesSent;
        });
      } catch {
        // A connection closed meanwhile.
      }
    }
    return sent;
  });
}

/** How many times the page asked for the camera or microphone, and for a screen. */
export async function deviceRequests(
  page: Page,
): Promise<{ userMedia: number; displayMedia: number }> {
  return page.evaluate(() => {
    const state = (window as unknown as { __yankiE2eMedia?: PageMedia }).__yankiE2eMedia;
    return { userMedia: state?.userMedia ?? 0, displayMedia: state?.displayMedia ?? 0 };
  });
}

/** What the app wrote to the clipboard (the last write). */
export async function copiedText(page: Page): Promise<string | undefined> {
  return page.evaluate(() =>
    (window as unknown as { __yankiE2eMedia?: PageMedia }).__yankiE2eMedia?.copied.at(-1),
  );
}

/**
 * Ends the page's screen capture as the browser's own "stop sharing" does: the source ends the
 * track (it stops and fires `ended`; a headless browser has no bar to press).
 */
export async function endCaptureLikeTheBrowser(page: Page): Promise<number> {
  return page.evaluate(() => {
    const state = (window as unknown as { __yankiE2eMedia?: PageMedia }).__yankiE2eMedia;
    let ended = 0;
    for (const track of state?.display ?? []) {
      if (track.readyState === 'ended') continue;
      track.stop();
      track.dispatchEvent(new Event('ended'));
      ended += 1;
    }
    return ended;
  });
}

/**
 * Closes the page's peer connections (with `cut()` and the media signal cut: the page has no
 * connection left to the media server; a headless browser's offline switch does not reach WebRTC).
 */
export async function closePeerConnections(page: Page): Promise<number> {
  return page.evaluate(() => {
    const state = (window as unknown as { __yankiE2eMedia?: PageMedia }).__yankiE2eMedia;
    let closed = 0;
    for (const pc of state?.pcs ?? []) {
      if (pc.connectionState === 'closed') continue;
      pc.close();
      closed += 1;
    }
    return closed;
  });
}

// -------------------------------------------------------------------------------------------------
// LiveKit's own view
// -------------------------------------------------------------------------------------------------

/** A participant as LiveKit's room service lists it. */
export interface LiveKitParticipant {
  readonly sid: string;
  readonly identity: string;
  readonly canPublish: boolean;
  readonly tracks: readonly {
    readonly sid: string;
    readonly source: string;
    readonly muted: boolean;
  }[];
}

function roomServiceToken(runDir: string, room: string): { url: string; token: string } {
  const { url, apiKey, secret } = JSON.parse(
    readFileSync(join(runDir, MEDIA_LIVEKIT_FOLDER, 'room-service.json'), 'utf8'),
  ) as { url: string; apiKey: string; secret: string };
  const now = Math.floor(Date.now() / 1000);
  const part = (value: unknown) => Buffer.from(JSON.stringify(value)).toString('base64url');
  const unsigned = `${part({ alg: 'HS256', typ: 'JWT' })}.${part({
    iss: apiKey,
    sub: 'e2e-meetings',
    nbf: now - 5,
    exp: now + 60,
    video: { roomAdmin: true, room },
  })}`;
  return {
    url,
    token: `${unsigned}.${createHmac('sha256', secret).update(unsigned).digest('base64url')}`,
  };
}

/** The participants of room `room` (a call's id) as LiveKit holds them now. */
export async function liveKitParticipants(room: string): Promise<LiveKitParticipant[]> {
  const { url, token } = roomServiceToken(readRigInfo().runDir, room);
  const response = await fetch(`${url}/twirp/livekit.RoomService/ListParticipants`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' },
    body: JSON.stringify({ room }),
    signal: AbortSignal.timeout(10_000),
  });
  if (response.status === 404) return [];
  if (!response.ok) throw new Error(`LiveKit ListParticipants: ${String(response.status)}`);
  type Raw = Record<string, unknown>;
  const text = (value: unknown): string =>
    typeof value === 'string' ? value : typeof value === 'number' ? String(value) : '';
  const body = (await response.json()) as { participants?: Raw[] };
  return (body.participants ?? []).map((raw) => {
    const permission = (raw.permission ?? {}) as Raw;
    const tracks = (Array.isArray(raw.tracks) ? raw.tracks : []) as Raw[];
    return {
      sid: text(raw.sid),
      identity: text(raw.identity),
      canPublish: (permission.canPublish ?? permission.can_publish) === true,
      tracks: tracks.map((track) => ({
        sid: text(track.sid),
        source: text(track.source),
        muted: track.muted === true,
      })),
    };
  });
}

/**
 * Whether the run's LiveKit wrote `message` for `identity` in `room` (its own log in the run's
 * folder, info level: one JSON object of fields after the message). The media server's own word
 * where a client cannot tell (a refused publish has no answer the library can read).
 */
export function liveKitLogged(room: string, identity: string, message: string): boolean {
  const text = readFileSync(
    join(readRigInfo().runDir, MEDIA_LIVEKIT_FOLDER, 'livekit.log'),
    'utf8',
  );
  return text
    .split(/\r?\n/)
    .some(
      (line) =>
        line.includes(`\t${message}\t`) &&
        line.includes(`"room": "${room}"`) &&
        line.includes(`"participant": "${identity}"`),
    );
}

/** The participant sids LiveKit holds for each identity in `room`. */
export async function sidsByIdentity(room: string): Promise<Map<string, string>> {
  return new Map((await liveKitParticipants(room)).map((p) => [p.identity, p.sid]));
}

// -------------------------------------------------------------------------------------------------
// Receiving, judged from the statistics
// -------------------------------------------------------------------------------------------------

/** The page's totals of what it receives from `participantSid`, by kind. */
function totals(
  seen: readonly Inbound[],
  participantSid: string,
  kind: 'audio' | 'video',
): { bytes: number; frames: number; width: number; energy: number } {
  const mine = seen.filter((s) => s.kind === kind && s.participantSid === participantSid);
  return {
    bytes: mine.reduce((sum, s) => sum + s.bytes, 0),
    frames: mine.reduce((sum, s) => sum + s.frames, 0),
    width: Math.max(0, ...mine.map((s) => s.width)),
    energy: mine.reduce((sum, s) => sum + s.energy, 0),
  };
}

/**
 * Waits until `page` decodes `identity`'s video in `room`: decoded frames keep coming (ten more
 * after the first look), at a real width (at least `minWidth`). The sid is read from LiveKit on
 * each look (a reconnect gives the person a new one).
 */
export async function decodesVideo(
  page: Page,
  room: string,
  identity: string,
  options: { readonly minWidth?: number; readonly message?: string } = {},
): Promise<number> {
  let first = -1;
  let width = 0;
  await expect
    .poll(
      async () => {
        const sid = (await sidsByIdentity(room)).get(identity) ?? '';
        const now = totals(await inbound(page), sid, 'video');
        width = now.width;
        if (sid === '' || now.width < (options.minWidth ?? 1)) return false;
        if (first < 0) first = now.frames;
        return now.frames > first + 10;
      },
      { timeout: MEDIA_WAIT, message: options.message ?? `decodes ${identity}'s video` },
    )
    .toBe(true);
  return width;
}

/** Waits until `page` hears `identity` in `room`: audio packets and audio energy keep rising. */
export async function hearsAudio(
  page: Page,
  room: string,
  identity: string,
  message?: string,
): Promise<void> {
  let first: { bytes: number; energy: number } | null = null;
  await expect
    .poll(
      async () => {
        const sid = (await sidsByIdentity(room)).get(identity) ?? '';
        if (sid === '') return false;
        const now = totals(await inbound(page), sid, 'audio');
        if (first === null) {
          first = now;
          return false;
        }
        return now.bytes > first.bytes + 2_000 && now.energy > first.energy;
      },
      { timeout: MEDIA_WAIT, message: message ?? `hears ${identity}` },
    )
    .toBe(true);
}

/** What `page` has received from `identity` so far (bytes and audio energy), summed over kinds. */
export async function receivedFrom(
  page: Page,
  room: string,
  identity: string,
): Promise<{ audioBytes: number; energy: number; videoBytes: number; frames: number }> {
  const sid = (await sidsByIdentity(room)).get(identity) ?? '';
  const seen = await inbound(page);
  const audio = totals(seen, sid, 'audio');
  const video = totals(seen, sid, 'video');
  return {
    audioBytes: audio.bytes,
    energy: audio.energy,
    videoBytes: video.bytes,
    frames: video.frames,
  };
}

// -------------------------------------------------------------------------------------------------
// Meetings, links and tokens
// -------------------------------------------------------------------------------------------------

/** A call as the API returns it (the fields the flows read). */
export interface CallView {
  readonly id: string;
  readonly kind: string;
  readonly state: string;
  readonly webinar?: boolean;
  readonly secret?: string;
  readonly role?: string;
  readonly participants?: readonly {
    readonly userId: string;
    readonly state: string;
    readonly role: string;
  }[];
}

/** The media pair a seat gets (`{"call", "media"}` answers). */
export interface MediaPair {
  readonly url: string;
  readonly token: string;
}

/**
 * Keeps the last media pair the node handed `page` (a join, a locate, an accept): the latest token
 * the product gave this person, held in memory to be tried against the media server.
 */
export function keepPairs(page: Page): { last(): MediaPair | undefined; count(): number } {
  let last: MediaPair | undefined;
  let count = 0;
  page.on('response', (response: Response) => {
    const path = new URL(response.url()).pathname;
    if (response.request().method() !== 'POST' || !/^\/api\/v1\/(calls|meetings)\//.test(path))
      return;
    if (!response.ok()) return;
    void response
      .json()
      .then((body: { media?: MediaPair }) => {
        if (body.media?.token !== undefined) {
          last = body.media;
          count += 1;
        }
      })
      .catch(() => undefined);
  });
  return { last: () => last, count: () => count };
}

/** The media signal sockets `page` opened (their path only: the query carries the token). */
export function mediaSockets(page: Page): { opened(): number; longestLine(): number } {
  let opened = 0;
  let longest = 0;
  page.on('websocket', (socket) => {
    const url = new URL(socket.url());
    if (!url.pathname.startsWith('/media/')) return;
    opened += 1;
    longest = Math.max(longest, `GET ${url.pathname}${url.search} HTTP/1.1`.length);
  });
  return { opened: () => opened, longestLine: () => longest };
}

/** The web build's media chunk (`assets/media-*.js`), by its path on the node. */
function mediaChunkPath(): string {
  const { webDir } = readRigInfo();
  const found = readdirSync(join(webDir, 'assets')).filter((name) =>
    /^media-[\w-]+\.js$/.test(name),
  );
  if (found.length !== 1)
    throw new Error(`expected one media chunk, found ${String(found.length)}`);
  return `/assets/${found[0] ?? ''}`;
}

/** What the flows use of the page's media library (`livekitLibrary`, src/features/calls/room/media.ts). */
export interface PageLibrary {
  createRoom(speaker?: string): {
    connect(url: string, token: string): Promise<void>;
    disconnect(stop?: boolean): Promise<void>;
    on(event: 'disconnected', listener: () => void): unknown;
    localParticipant: {
      permissions?: { canPublish: boolean; canPublishSources: unknown[] };
      publishTrack(track: unknown, options?: { source: string }): Promise<unknown>;
    };
  };
  createMicrophone(deviceId?: string): Promise<{ stop(): void }>;
}

/**
 * The page's own media library, for `page.evaluate`: loads the web's media chunk (the module
 * instance the app itself uses) and finds the library among its exports by what it can do, since
 * a build may rename them. test/calls/reconnect-policy.test.ts holds the module to that export.
 */
export function pageLibrary(page: Page): Promise<JSHandle<PageLibrary>> {
  return page.evaluateHandle(async (chunk) => {
    const module = (await import(chunk)) as Record<string, unknown>;
    const library = Object.values(module).find(
      (value): value is PageLibrary =>
        typeof value === 'object' &&
        value !== null &&
        typeof (value as Partial<PageLibrary>).createRoom === 'function' &&
        typeof (value as Partial<PageLibrary>).createMicrophone === 'function',
    );
    if (library === undefined)
      throw new Error(
        `the media chunk exports no library (livekitLibrary in room/media.ts); it exports ${Object.keys(module).join(', ')}`,
      );
    return library;
  }, mediaChunkPath());
}

/**
 * Tries `pair` against the media server with the page's own media library (`pageLibrary`), not
 * through the product's interface: connects, and with `publish` also publishes the fake microphone
 * after making the library believe it may (its own permission check is the client's; the media
 * server's is the one under test). Returns what happened: `refused` (the connection was refused,
 * with the media server's HTTP status when the library had one), `no-answer` (neither within
 * 20 s), `connected` (and, with
 * `publish`, `published` or `publish-refused`). Always disconnects. The error's text is not
 * returned (it may carry the address).
 */
export async function tryPairInPage(
  page: Page,
  pair: MediaPair,
  options: { readonly publish?: boolean } = {},
): Promise<{
  connect: 'connected' | 'refused' | 'no-answer';
  /** The library's reason for the refusal (`NotAllowed`: the media server refused the token). */
  reason?: string;
  /** The refusal's HTTP status, when the library had one (the media server's answer). */
  status?: number;
  publish?: 'published' | 'publish-refused';
  /** The refused publish's status (403: the library's own check refused it, not the server). */
  publishStatus?: number;
}> {
  return page.evaluate(
    async ({ library, url, token, publish }) => {
      const room = library.createRoom();
      try {
        // The library retries a refused signal connection for a while; a refusal is quick.
        const connected = await Promise.race([
          room.connect(url, token).then(
            () => ({ ok: true as const }),
            (error: unknown) => {
              const { status, reasonName } = (error ?? {}) as {
                status?: unknown;
                reasonName?: unknown;
              };
              return {
                ok: false as const,
                ...(typeof status === 'number' ? { status } : {}),
                ...(typeof reasonName === 'string' ? { reason: reasonName } : {}),
              };
            },
          ),
          new Promise<null>((resolve) => {
            setTimeout(() => {
              resolve(null);
            }, 20_000);
          }),
        ]);
        if (connected === null) return { connect: 'no-answer' as const };
        if (!connected.ok) {
          const { ok: _ok, ...why } = connected;
          return { connect: 'refused' as const, ...why };
        }
        if (!publish) return { connect: 'connected' as const };
        const microphone = await library.createMicrophone();
        const permissions = room.localParticipant.permissions;
        if (permissions !== undefined) {
          permissions.canPublish = true;
          permissions.canPublishSources = [];
        }
        try {
          await room.localParticipant.publishTrack(microphone, { source: 'microphone' });
          return { connect: 'connected' as const, publish: 'published' as const };
        } catch (error: unknown) {
          // The library's own permission check answers 403 at once; anything else is the media
          // server not taking the track (it answers nothing, or refuses).
          const status = (error ?? {}) as { status?: unknown };
          return {
            connect: 'connected' as const,
            publish: 'publish-refused' as const,
            ...(typeof status.status === 'number' ? { publishStatus: status.status } : {}),
          };
        } finally {
          microphone.stop();
        }
      } finally {
        await room.disconnect(true).catch(() => undefined);
      }
    },
    {
      library: await pageLibrary(page),
      url: pair.url,
      token: pair.token,
      publish: options.publish === true,
    },
  );
}

/** A meeting's link as the app makes it: `/meet/<id>#<secret>` on the node's origin. */
export function linkOf(origin: string, call: CallView): string {
  if (call.secret === undefined) throw new Error('the call carries no secret');
  return `${origin}/meet/${call.id}#${call.secret}`;
}

/** Every request line, console line and same-origin history entry of `page` carrying `secret`. */
export function watchSecret(
  page: Page,
  secret: () => string | undefined,
): {
  carried: string[];
  history(): Promise<void>;
} {
  const carried: string[] = [];
  const has = (text: string): boolean => {
    const value = secret();
    return value !== undefined && value !== '' && text.includes(value);
  };
  page.on('request', (request) => {
    if (has(request.url()))
      carried.push(`request line: ${request.method()} ${new URL(request.url()).pathname}`);
  });
  page.on('websocket', (socket) => {
    if (has(socket.url())) carried.push(`socket: ${new URL(socket.url()).pathname}`);
  });
  page.on('console', (message) => {
    if (has(message.text())) carried.push(`console: ${message.type()}`);
  });
  return {
    carried,
    async history() {
      // The tab's history entries of this origin (the Navigation API) and the current entry's state.
      const entries = await page.evaluate(() => {
        const nav = (window as unknown as { navigation?: { entries(): { url: string | null }[] } })
          .navigation;
        return {
          urls: nav === undefined ? [window.location.href] : nav.entries().map((e) => e.url ?? ''),
          state: JSON.stringify(window.history.state),
        };
      });
      for (const url of entries.urls)
        if (has(url)) carried.push(`history entry: ${new URL(url).pathname}`);
      if (has(entries.state)) carried.push('history state');
    },
  };
}

/** The participants' seats of a call as the server holds them. */
export async function seats(api: ServerView, callId: string): Promise<CallView> {
  return (await api.get<{ call: CallView }>(`/api/v1/calls/${callId}`)).call;
}

/** The person's own identity as the media server sees it (the user's id, T5). */
export function identityOf(person: { readonly userId: string }): string {
  return person.userId;
}

// -------------------------------------------------------------------------------------------------
// Steps in the call window
// -------------------------------------------------------------------------------------------------

/** The call window of a meeting titled `title`. */
export function meetingWindow(page: Page, t: Texts, title: string): Locator {
  return page.getByRole('region', { name: t.callRoom('windowLabel', { name: title }) });
}

/** The check before joining shows (P40 c), and the person joins. */
export async function joinPastCheck(page: Page, t: Texts): Promise<void> {
  const check = page.locator('[data-call-window="check"]');
  await expect(check).toBeVisible({ timeout: MEDIA_WAIT });
  await check.getByRole('button', { name: t.callRoom('checkJoin'), exact: true }).click();
  await expect(page.locator('[data-call-window="call"]')).toBeVisible({ timeout: MEDIA_WAIT });
}

/** The person turns their camera on in the window's control row. */
export async function turnCameraOn(window: Locator, t: Texts): Promise<void> {
  const camera = window.getByRole('button', { name: t.callKit('camera'), exact: true });
  await expect(camera).toHaveAttribute('aria-pressed', 'false', { timeout: MEDIA_WAIT });
  await camera.click();
  await expect(camera).toHaveAttribute('aria-pressed', 'true', { timeout: MEDIA_WAIT });
}

/** A meeting by link created over the API by `api`'s person (its host), with its secret. */
export async function createMeeting(
  api: ServerView,
  options: { readonly title: string; readonly webinar?: boolean },
): Promise<CallView> {
  const { call } = await api.post<{ call: CallView }>('/api/v1/meetings', {
    requestId: randomUUID(),
    title: options.title,
    webinar: options.webinar === true,
  });
  return call;
}

/** Opens `link` in `page` and joins past the check before joining; the meeting views are drawn. */
export async function joinByLink(
  page: Page,
  t: Texts,
  link: string,
  title: string,
): Promise<Locator> {
  await page.goto(link);
  await joinPastCheck(page, t);
  const window = meetingWindow(page, t, title);
  await expect(window.locator('[data-meeting]')).toBeVisible({ timeout: MEDIA_WAIT });
  return window;
}
