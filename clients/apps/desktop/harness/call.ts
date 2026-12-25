// The shell as one side of a real call (m5-shell-scenarios; docs/m5-plan.md K6, K7, T14, T18, P26, P40; README,
// "Gerçek arama"). The node has real media (callrig.ts: LiveKit 1.14.0 behind the node's signalling proxy, all on
// 127.0.0.1); one person is in the shell's test build (hidden, muted, Chromium's fake camera and microphone, the camera
// and the microphone granted by the shell's own handler, never by the fake media dialog), the other in the installed
// Edge, headless, with the same fake devices (the web flows' media browser: MEDIA_BROWSER_ARGS).
//
// Media is judged only from what each page itself decodes: the remote tile's own <video> (frames shown and their size,
// `getVideoPlaybackQuality`) and the page's peer connections' statistics (frames decoded, audio packets received and
// samples decoded that were not concealment), read through a recorder put into every document before the application's
// own script (MEDIA_STATS). A step never passes on an element being there.
//
// Nothing is shown on screen: the window starts hidden and is shown only off every monitor and without activation
// (`--test-bounds`, `--test-show`; the shell refuses any other show here, `--test-offscreen-only`); the ring's
// notification is recorded, never raised, and Windows' press on it is a second launch of the test build
// (`--test-toast-activate`); the tray's question is answered by a recorded answer (`--test-quit-answer`). No input is
// synthesised (the pages are driven through DevTools only), no sound reaches a speaker, no screen is captured.
import { spawn } from 'node:child_process';
import { mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { createHash, randomBytes, randomUUID } from 'node:crypto';
import { setTimeout as sleep } from 'node:timers/promises';
import { chromium } from 'playwright-core';
import type { Browser, BrowserContext, Page, Request } from 'playwright-core';
import { send, startDirectChat, timeline } from '../../web/e2e/flows/chat.ts';
import { drawingArgs, MEDIA_BROWSER_ARGS } from '../../web/e2e/flows/fixtures.ts';
import { texts } from '../../web/e2e/flows/text.ts';
import type { Texts } from '../../web/e2e/flows/text.ts';
import { deviceLines, recordDevices } from '../../web/e2e/rig/device-record.ts';
import type { DeviceEvent } from '../../web/e2e/rig/device-record.ts';
import { SESSION_COOKIE } from '../../web/e2e/rig/rig-info.ts';
import { liveKitLineTime } from '../../web/e2e/rig/livekit-log.ts';
import { MEDIA_LIVEKIT_FOLDER } from '../../web/e2e/rig/run-state.ts';
import { freePort } from '../../web/e2e/rig/server.ts';
import {
  attach,
  expect,
  Failure,
  invoke,
  launchShell,
  outRoot,
  OWN_DESKTOP,
  shellVersion,
  waitUntil,
} from './lib.ts';
import type { Entry, Shell } from './lib.ts';
import { closeWindow } from './flows.ts';
import { FAKE_DEVICES } from './media.ts';
import { Observer } from './observer.ts';
import { guard } from './people.ts';
import type { Guard } from './people.ts';
import { envelope, makeKey, manifest } from './update.ts';
import { CALL_SESSION_HOURS } from './callrig.ts';
import type { CallRig } from './callrig.ts';

interface Ctx {
  readonly call?: CallRig | null;
  readonly out: string;
  log(line: string): void;
}

type Scenario = (ctx: Ctx) => Promise<Record<string, unknown>>;

/** A real join's first steps take seconds on a shared machine: wait long, fail only when it never comes (T18). */
const MEDIA_WAIT = 60_000;
/** How long the window stays in the tray during the call (`CALL_TRAY_SECONDS`). */
const TRAY_SECONDS = Number(process.env.CALL_TRAY_SECONDS ?? '30');
/** How long the window stays minimised during the call (`CALL_MINIMISED_SECONDS`). */
const MINIMISED_SECONDS = Number(process.env.CALL_MINIMISED_SECONDS ?? '15');
/** Off every monitor (presence.ts uses the same). */
const OFF_SCREEN = '20000,20000,1200,800';

/** Seeded users of the media node (90; rig-info.ts), a pair per scenario: [in the shell, in Edge]. */
const PEOPLE = {
  real: [70, 71],
  tray: [72, 73],
  quit: [74, 75],
  update: [76, 77],
  second: [78, 79],
  front: [80, 81],
  crash: [82, 83],
} as const;

/**
 * Put into every document before the application's script: the page's peer connections (each one that took a
 * description) and a reading of their statistics, summed over the connections still open.
 */
const MEDIA_STATS = `(() => {
  if (window.__yankiPcs) return;
  const pcs = new Set();
  window.__yankiPcs = pcs;
  const P = RTCPeerConnection.prototype;
  for (const m of ['setLocalDescription', 'setRemoteDescription']) {
    const original = P[m];
    P[m] = function (...args) { pcs.add(this); return original.apply(this, args); };
  }
  window.__yankiMedia = async () => {
    const out = { pcs: 0, connected: 0, inVideoFrames: 0, inAudioPackets: 0, inAudioSamples: 0, inAudioConcealed: 0,
      outVideoFrames: 0, outAudioPackets: 0 };
    for (const pc of [...pcs]) {
      if (pc.connectionState === 'closed') { pcs.delete(pc); continue; }
      out.pcs += 1;
      if (pc.connectionState === 'connected') out.connected += 1;
      const stats = await pc.getStats();
      stats.forEach((s) => {
        if (s.type === 'inbound-rtp' && s.kind === 'video') out.inVideoFrames += s.framesDecoded || 0;
        if (s.type === 'inbound-rtp' && s.kind === 'audio') {
          out.inAudioPackets += s.packetsReceived || 0;
          out.inAudioSamples += s.totalSamplesReceived || 0;
          out.inAudioConcealed += s.concealedSamples || 0;
        }
        if (s.type === 'outbound-rtp' && s.kind === 'video') out.outVideoFrames += s.framesEncoded || 0;
        if (s.type === 'outbound-rtp' && s.kind === 'audio') out.outAudioPackets += s.packetsSent || 0;
      });
    }
    return out;
  };
})();`;

interface MediaStats {
  readonly pcs: number;
  readonly connected: number;
  readonly inVideoFrames: number;
  readonly inAudioPackets: number;
  readonly inAudioSamples: number;
  readonly inAudioConcealed: number;
  readonly outVideoFrames: number;
  readonly outAudioPackets: number;
}

interface Who {
  readonly ordinal: number;
  readonly userId: string;
  readonly displayName: string;
}

/**
 * A request about calls the page made (method, path, when it went out), kept to show what the page itself sent, and
 * its answer (status, when the harness saw it) or the browser's word that it failed.
 */
interface CallRequest {
  readonly at: number;
  readonly method: string;
  readonly path: string;
  status?: number;
  answeredAt?: number;
  failed?: string;
}

/**
 * What the page's realtime connection to the node did, as Playwright saw it (`watchFrames`): its opening and closing,
 * and each frame it received, by kind; a message frame also by conversation, seq, message kind and the card's call. No
 * address, no body, no token.
 */
interface FrameNote {
  readonly at: number;
  readonly what: string;
  readonly conversationId?: string;
  readonly seq?: string;
  readonly kind?: string;
  readonly callId?: string;
}

/** How many frame notes a side keeps (the latest). */
const FRAME_NOTES = 80;

interface Side {
  readonly label: string;
  readonly who: Who;
  /** Playwright's page (the shell's: the latest attachment). */
  page: Page;
  readonly t: Texts;
  readonly guards: Guard[];
  readonly requests: CallRequest[];
  readonly frames: FrameNote[];
}

/**
 * The shell's side. Playwright emulates the focus of the page it attaches to, and with it the page stays `visible`
 * when the window goes to the tray (seen: a page with Playwright attached never turned hidden); so while the window is
 * in the tray Playwright is detached (`detach`) and the page is read through a DevTools connection of our own that
 * emulates nothing (observer.ts), then attached again (`reattach`).
 */
interface ShellSide extends Side {
  readonly shell: Shell;
  readonly rig: CallRig;
  readonly port: number;
  browser: Browser | null;
  observer: Observer | null;
}

interface EdgeSide extends Side {
  readonly context: BrowserContext;
}

const isShell = (side: Side): side is ShellSide => 'shell' in side;

/** Evaluates `expression` in the side's page (a promise is awaited), through whichever connection is attached. */
async function inPage<T>(side: Side, expression: string): Promise<T> {
  if (isShell(side) && side.observer !== null) return (await side.observer.eval(expression)) as T;
  return side.page.evaluate<T>(expression);
}

/** Playwright off the shell's page (the window goes to the tray): our own DevTools connection reads it meanwhile. */
async function detach(side: ShellSide): Promise<void> {
  await side.browser?.close();
  side.browser = null;
  side.observer = await Observer.open(side.port, side.rig.nodeUrl);
}

/** Playwright on the shell's page again, with the guard, the recorder and the requests' watch. */
async function reattach(side: ShellSide): Promise<void> {
  const errors = side.observer?.errors ?? [];
  side.observer?.close();
  side.observer = null;
  expect(
    errors.length === 0,
    `uncaught page errors while Playwright was off: ${errors.join('; ')}`,
  );
  const { browser, context, page } = await attach(side.port, side.rig.nodeUrl);
  side.browser = browser;
  side.page = page;
  side.guards.push(await guard(context));
  await context.addInitScript(MEDIA_STATS);
  watchCalls(page, side.requests);
  watchFrames(page, side.frames);
}

function need(ctx: Ctx): CallRig {
  if (ctx.call === undefined || ctx.call === null)
    throw new Failure('this run started no node with real media (main.ts, CALL_NODE)');
  return ctx.call;
}

/** A fresh folder directly under the run's output folder, with a short name (a WebView2 profile's path limit). */
function fresh(name: string): string {
  const path = join(outRoot(), name);
  rmSync(path, { recursive: true, force: true });
  mkdirSync(path, { recursive: true });
  return path;
}

async function who(rig: CallRig, ordinal: number): Promise<Who> {
  const r = await rig.api(ordinal, '/api/v1/auth/session');
  const body = r.body as { userId?: string; displayName?: string };
  if (r.status !== 200 || body.userId === undefined || body.displayName === undefined)
    throw new Failure(
      `no session for user ${String(ordinal)} on the media node: ${String(r.status)}`,
    );
  return { ordinal, userId: body.userId, displayName: body.displayName };
}

/** The seeded session as the browser cookie (host-only, Secure; loopback is a secure context). */
async function signIn(context: BrowserContext, rig: CallRig, ordinal: number): Promise<void> {
  await context.addCookies([
    {
      name: SESSION_COOKIE,
      value: rig.token(ordinal),
      domain: new URL(rig.nodeUrl).hostname,
      path: '/',
      httpOnly: true,
      secure: true,
      sameSite: 'Lax',
      expires: Math.floor(Date.now() / 1000) + (CALL_SESSION_HOURS - 1) * 3600,
    },
  ]);
}

/**
 * Records the page's requests about calls (the path only; no query, no header, no body) and their answers' status. The
 * answer's time is when the harness saw it, never earlier than the page got it.
 */
function watchCalls(page: Page, seen: CallRequest[] = []): CallRequest[] {
  const mine = new WeakMap<Request, CallRequest>();
  page.on('request', (request) => {
    const path = new URL(request.url()).pathname;
    if (path.startsWith('/api/v1/calls') || /^\/api\/v1\/conversations\/[^/]+\/calls/.test(path)) {
      const q: CallRequest = { at: Date.now(), method: request.method(), path };
      mine.set(request, q);
      seen.push(q);
    }
  });
  page.on('response', (response) => {
    const q = mine.get(response.request());
    if (q !== undefined) {
      q.status = response.status();
      q.answeredAt = Date.now();
    }
  });
  page.on('requestfailed', (request) => {
    const q = mine.get(request);
    if (q !== undefined) q.failed = request.failure()?.errorText ?? 'failed';
  });
  return seen;
}

/** A received frame of the node's realtime connection, by kind (and, for a message, where it goes). */
function frameNote(payload: string): Omit<FrameNote, 'at'> {
  try {
    const frame = JSON.parse(payload) as Record<string, unknown>;
    const what = Object.keys(frame).find((k) => typeof frame[k] === 'object') ?? 'unknown';
    const body = frame[what] as { message?: Record<string, unknown> | null } | null;
    const m = body?.message;
    if (m === undefined || m === null) return { what };
    const call = m.call as { callId?: unknown } | undefined;
    return {
      what,
      conversationId: String(m.conversationId),
      seq: String(m.seq),
      kind: typeof m.kind === 'string' ? m.kind : 'MESSAGE_KIND_TEXT',
      ...(typeof call?.callId === 'string' ? { callId: call.callId.toLowerCase() } : {}),
    };
  } catch {
    return { what: 'unreadable' };
  }
}

/**
 * Records what the page's realtime connection to the node (its `/ws`) does from now on: a connection opened before is
 * not seen (the shell's page after `reattach`). The media server's connection is left out.
 */
function watchFrames(page: Page, notes: FrameNote[]): void {
  const note = (n: Omit<FrameNote, 'at'>) => {
    notes.push({ at: Date.now(), ...n });
    if (notes.length > FRAME_NOTES) notes.splice(0, notes.length - FRAME_NOTES);
  };
  page.on('websocket', (ws) => {
    if (new URL(ws.url()).pathname !== '/ws') return;
    note({ what: 'open' });
    ws.on('framereceived', ({ payload }) => {
      if (typeof payload === 'string') note(frameNote(payload));
    });
    ws.on('socketerror', () => {
      note({ what: 'socket error' });
    });
    ws.on('close', () => {
      note({ what: 'close' });
    });
  });
}

async function pageTexts(page: Page): Promise<Texts> {
  const lang = await page.evaluate(() => document.documentElement.lang);
  return texts(lang.startsWith('en') ? 'en' : 'tr');
}

/**
 * The shell's test build on the media node, hidden: the seeded user signed in, the recorder and the guard on every
 * document. Extra switches go after the call's (the update round's). The caller quits it (`shell.quit()`).
 */
async function inShell(
  rig: CallRig,
  name: string,
  data: string,
  ordinal: number,
  devices: DeviceEvent[],
  extra: readonly string[] = [],
): Promise<ShellSide> {
  const port = await freePort();
  const shell = await launchShell({
    name,
    data,
    args: [
      '--test-installed-url',
      `${rig.nodeUrl}/`,
      '--test-debug-port',
      String(port),
      ...FAKE_DEVICES,
      // LiveKit announces only 127.0.0.1 (docs/spike-media.md 1): WebRTC must accept loopback candidates.
      '--test-browser-arg',
      '--allow-loopback-in-peer-connection',
      '--test-browser-arg',
      '--disable-gpu',
      ...extra,
    ],
  });
  try {
    await shell.waitFor('bridge.granted', () => true, 60_000);
    const { browser, context, page } = await attach(port, rig.nodeUrl);
    const g = await guard(context);
    await recordDevices(context, 'shell', devices);
    await context.addInitScript(MEDIA_STATS);
    await signIn(context, rig, ordinal);
    const requests = watchCalls(page);
    const frames: FrameNote[] = [];
    watchFrames(page, frames);
    const mark = Date.now();
    await page.goto(`${rig.nodeUrl}/`);
    await shell.waitFor('bridge.hello', (e) => e.t >= mark, 30_000);
    return {
      label: 'shell',
      who: await who(rig, ordinal),
      page,
      t: await pageTexts(page),
      guards: [g],
      requests,
      frames,
      shell,
      rig,
      port,
      browser,
      observer: null,
    };
  } catch (error) {
    await shell.quit();
    throw error;
  }
}

/** The other person: the installed Edge, headless, fake devices, muted, camera and microphone allowed for the node. */
async function inEdge(
  rig: CallRig,
  ordinal: number,
  profile: string,
  devices: DeviceEvent[],
): Promise<EdgeSide> {
  const context = await chromium.launchPersistentContext(profile, {
    channel: 'msedge',
    headless: true,
    viewport: { width: 1280, height: 800 },
    locale: 'tr-TR',
    timezoneId: 'Europe/Istanbul',
    // In software, as the web flows' browsers: a locked Windows session ends its cameras otherwise (fixtures.ts).
    args: [...MEDIA_BROWSER_ARGS, ...drawingArgs('software')],
  });
  try {
    await context.grantPermissions(['camera', 'microphone'], { origin: rig.nodeUrl });
    const g = await guard(context);
    await recordDevices(context, 'edge', devices);
    await context.addInitScript(MEDIA_STATS);
    await signIn(context, rig, ordinal);
    const page = context.pages()[0] ?? (await context.newPage());
    const requests = watchCalls(page);
    const frames: FrameNote[] = [];
    watchFrames(page, frames);
    await page.goto(`${rig.nodeUrl}/`);
    return {
      label: 'edge',
      who: await who(rig, ordinal),
      page,
      t: texts('tr'),
      guards: [g],
      requests,
      frames,
      context,
    };
  } catch (error) {
    await context.close();
    throw error;
  }
}

/** Shows the shell's window off every monitor, without activation (it never takes the focus here). */
async function showOffScreen(shell: Shell): Promise<void> {
  const at = Date.now();
  await shell.second(['--test-bounds', OFF_SCREEN]);
  await shell.second(['--test-show']);
  await shell.waitFor('test.shown', (e) => e.t >= at);
}

const visibility = (side: Side) => inPage<string>(side, 'document.visibilityState');

/**
 * Top-level windows of other processes owned by a window of the shell (class name and process name; no title): a
 * question WebView2 or Windows puts over the shell's window, such as Windows' credential dialog, shows here. The pid
 * is handed over in the environment.
 */
const OWNED_WINDOWS = `$ErrorActionPreference = 'Stop'
Add-Type @'
using System; using System.Text; using System.Runtime.InteropServices;
public static class YankiOwned {
  public delegate bool P(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(P p, IntPtr l);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint c);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
}
'@
$shell = [uint32]$env:YANKI_SHELL_PID
$mine = New-Object System.Collections.Generic.HashSet[long]
$all = New-Object System.Collections.ArrayList
[void][YankiOwned]::EnumWindows({ param($h, $l) [void]$all.Add($h); return $true }, [IntPtr]::Zero)
foreach ($h in $all) { $p = 0; [void][YankiOwned]::GetWindowThreadProcessId($h, [ref]$p); if ($p -eq $shell) { [void]$mine.Add($h.ToInt64()) } }
foreach ($h in $all) {
  $owner = [YankiOwned]::GetWindow($h, 4).ToInt64()
  if ($owner -ne 0 -and $mine.Contains($owner)) {
    $p = 0; [void][YankiOwned]::GetWindowThreadProcessId($h, [ref]$p)
    if ($p -ne $shell) {
      $c = New-Object System.Text.StringBuilder 256; [void][YankiOwned]::GetClassName($h, $c, 256)
      $name = (Get-Process -Id $p -ErrorAction SilentlyContinue).ProcessName
      "$($c.ToString())|$name|$([YankiOwned]::IsWindowVisible($h))"
    }
  }
}
'end'`;

async function ownedWindows(shell: Shell): Promise<string[]> {
  const pid = shell.child.pid;
  if (pid === undefined || shell.exitCode() !== null) return [];
  const { stdout, code } = await new Promise<{ stdout: string; code: number | null }>((ok) => {
    const ps = spawn(
      'powershell.exe',
      ['-NoProfile', '-NonInteractive', '-Command', OWNED_WINDOWS],
      {
        windowsHide: true,
        env: { ...process.env, YANKI_SHELL_PID: String(pid) },
      },
    );
    let text = '';
    ps.stdout.on('data', (d: Buffer) => (text += d.toString()));
    ps.on('close', (c) => {
      ok({ stdout: text, code: c });
    });
    ps.on('error', () => {
      ok({ stdout: '', code: null });
    });
  });
  const found = stdout
    .split(/\r?\n/)
    .map((l) => l.trim())
    .filter((l) => l !== '');
  if (code !== 0 || found.pop() !== 'end')
    throw new Failure(`the look for windows over the shell's failed (exit ${String(code)})`);
  return found;
}

/**
 * No window of another process sits over the shell's (a question of WebView2's, Windows' credential dialog): the
 * node with real media has Windows sign-in off (callrig.ts), and a question would also hold the page.
 */
async function expectNoQuestion(shell: Shell): Promise<void> {
  const owned = await ownedWindows(shell);
  expect(
    owned.length === 0,
    `a window over the shell's (class|process|visible): ${JSON.stringify(owned)}`,
  );
}

/** Closes the window as the person closes it (WM_CLOSE): the application stays in the tray and the page is hidden. */
async function toTray(side: ShellSide): Promise<string> {
  const closedAt = Date.now();
  const answer = await closeWindow(side.shell.child.pid ?? 0);
  try {
    await side.shell.waitFor('window.hidden', (e) => e.t >= closedAt, 15_000);
  } catch (error) {
    // A disabled window refuses WM_CLOSE: name what holds it (a window of another process it owns).
    throw new Failure(
      `the window did not go to the tray (CloseMainWindow: ${answer}; windows it owns: ${JSON.stringify(await ownedWindows(side.shell))}): ${String(error)}`,
    );
  }
  await waitUntil(
    'the page is hidden in the tray',
    async () => (await visibility(side)) === 'hidden',
    10_000,
  );
  return answer;
}

const lines = (shell: Shell, kind: string, since = 0, where: (e: Entry) => boolean = () => true) =>
  shell.entries().filter((e) => e.kind === kind && e.t >= since && where(e));

/** The call window of `side` with `other` (the region the call screen labels by the other person's name). */
const callWindow = (side: Side, other: Side) =>
  side.page.getByRole('region', {
    name: side.t.callRoom('windowLabel', { name: other.who.displayName }),
  });

/**
 * The conversation header's "call" button. Matched exactly: a role's name is matched as a substring otherwise, and in
 * English "Call" is also the start of a call card's "Call back" in the same page.
 */
const callButton = (side: Side) =>
  side.page.getByRole('button', { name: side.t.calls('startCall'), exact: true });

/** Opens a conversation by its address and waits until its "call" button is there. */
async function openChat(side: Side, rig: CallRig, conversationId: string): Promise<void> {
  await side.page.goto(`${rig.nodeUrl}/chat/${conversationId}`);
  await callButton(side).waitFor({ timeout: 30_000 });
}

/** Starts a call from the open conversation and returns its id (the server's answer). */
async function startCall(caller: Side, conversationId: string): Promise<string> {
  const started = caller.page.waitForResponse(
    (response) =>
      response.request().method() === 'POST' &&
      new URL(response.url()).pathname === `/api/v1/conversations/${conversationId}/calls`,
    { timeout: 30_000 },
  );
  await callButton(caller).click();
  const response = await started;
  expect(
    response.status() < 300,
    `${caller.label}: starting the call: ${String(response.status())}`,
  );
  return ((await response.json()) as { call: { id: string } }).call.id;
}

/** A browser's own ring: its box, answered by the person. */
async function answerInPage(callee: Side, caller: Side): Promise<void> {
  const ring = callee.page.getByRole('dialog', { name: caller.who.displayName });
  await ring.waitFor({ timeout: MEDIA_WAIT });
  await ring.getByRole('button', { name: callee.t.callKit('answer'), exact: true }).click();
}

/** A ringing call joins with the camera off (P40 c): the person turns it on. */
async function cameraOn(side: Side, other: Side): Promise<void> {
  const window = callWindow(side, other);
  await window.waitFor({ timeout: MEDIA_WAIT });
  const camera = window.getByRole('button', { name: side.t.callKit('camera'), exact: true });
  await waitUntil(
    `${side.label}: the camera is off at the join`,
    async () => (await camera.getAttribute('aria-pressed')) === 'false',
    MEDIA_WAIT,
  );
  await camera.click();
  await waitUntil(
    `${side.label}: the camera is on`,
    async () => (await camera.getAttribute('aria-pressed')) === 'true',
    MEDIA_WAIT,
  );
}

interface Shown {
  readonly frames: number;
  readonly width: number;
  readonly height: number;
}

/** Frames the page has shown of `userId`'s video so far (the remote tile's own element), and its size. */
function videoFrames(side: Side, userId: string): Promise<Shown | null> {
  return inPage<Shown | null>(
    side,
    `(() => {
      const video = document.querySelector('video[data-call-video="${userId}"]');
      if (video === null) return null;
      return { frames: video.getVideoPlaybackQuality().totalVideoFrames, width: video.videoWidth, height: video.videoHeight };
    })()`,
  );
}

const mediaOf = (side: Side) => inPage<MediaStats>(side, 'window.__yankiMedia()');

/** Per second over `ms`: what the page's connections received, decoded and sent. */
interface Flow {
  readonly seconds: number;
  readonly videoFramesDecoded: number;
  readonly audioPackets: number;
  /** Audio samples decoded from packets (concealment left out). */
  readonly audioSamples: number;
  readonly concealedShare: number;
  readonly videoFramesEncoded: number;
  readonly audioPacketsSent: number;
  readonly connected: number;
}

async function flowOver(side: Side, ms: number): Promise<Flow> {
  const a = await mediaOf(side);
  const started = Date.now();
  await sleep(ms);
  const b = await mediaOf(side);
  const s = (Date.now() - started) / 1000;
  const samples = b.inAudioSamples - a.inAudioSamples;
  const concealed = b.inAudioConcealed - a.inAudioConcealed;
  const per = (v: number) => Math.round((v / s) * 10) / 10;
  return {
    seconds: Math.round(s * 10) / 10,
    videoFramesDecoded: per(b.inVideoFrames - a.inVideoFrames),
    audioPackets: per(b.inAudioPackets - a.inAudioPackets),
    audioSamples: per(samples - concealed),
    concealedShare: samples > 0 ? Math.round((concealed / samples) * 1000) / 1000 : 1,
    videoFramesEncoded: per(b.outVideoFrames - a.outVideoFrames),
    audioPacketsSent: per(b.outAudioPackets - a.outAudioPackets),
    connected: b.connected,
  };
}

/** Audio really arrives and is decoded: packets keep coming and samples are decoded from them, not concealed. */
const audioFlows = (f: Flow) => f.audioPackets >= 10 && f.audioSamples > 1000;

/** `viewer` decodes and shows `sender`'s video: frames keep coming, with a real size. */
async function decodes(viewer: Side, sender: Side, label: string): Promise<Shown> {
  let first = 0;
  await waitUntil(
    `${label}: ${viewer.label} shows ${sender.label}'s video`,
    async () => {
      const seen = await videoFrames(viewer, sender.who.userId);
      if (seen === null || seen.width === 0 || seen.frames === 0) return false;
      first = seen.frames;
      return true;
    },
    MEDIA_WAIT,
  );
  const seen: { last: Shown | null } = { last: null };
  await waitUntil(
    `${label}: ${viewer.label} keeps showing ${sender.label}'s video`,
    async () => {
      seen.last = await videoFrames(viewer, sender.who.userId);
      return (seen.last?.frames ?? 0) > first + 10;
    },
    MEDIA_WAIT,
  );
  if (seen.last === null) throw new Failure('unreachable');
  return seen.last;
}

/** `viewer` receives and decodes `sender`'s audio. */
async function hears(viewer: Side, label: string): Promise<Flow> {
  const read: { flow: Flow | null } = { flow: null };
  await waitUntil(
    `${label}: ${viewer.label} decodes the other's audio`,
    async () => {
      read.flow = await flowOver(viewer, 2000);
      return audioFlows(read.flow);
    },
    MEDIA_WAIT,
  );
  if (read.flow === null) throw new Failure('unreachable');
  return read.flow;
}

/** Both ways: each side shows the other's video and decodes the other's audio. */
async function bothWays(a: Side, b: Side, label: string): Promise<Record<string, unknown>> {
  return {
    [`${a.label} shows`]: await decodes(a, b, label),
    [`${b.label} shows`]: await decodes(b, a, label),
    [`${a.label} hears`]: await hears(a, label),
    [`${b.label} hears`]: await hears(b, label),
  };
}

/** The call's length as the window shows it (m:ss, or h:mm:ss), in seconds; null when not shown. */
function lengthSeconds(text: string | null | undefined): number | null {
  const m = /^(?:(\d+):)?(\d+):(\d{2})$/.exec((text ?? '').trim());
  if (m === null) return null;
  return Number(m[1] ?? '0') * 3600 + Number(m[2]) * 60 + Number(m[3]);
}

/**
 * The length in the call window's header, read from the document (no Playwright locator: its actionability waits need
 * animation frames, which a hidden page does not get, and in the tray Playwright is off).
 */
async function lengthOf(side: Side, other: Side): Promise<number | null> {
  const label = JSON.stringify(side.t.callRoom('windowLabel', { name: other.who.displayName }));
  const text = await inPage<string | null>(
    side,
    `(() => {
      const region = [...document.querySelectorAll('[aria-label]')].find((e) => e.getAttribute('aria-label') === ${label});
      const header = region === undefined ? null : region.querySelector('header');
      if (header === null) return null;
      for (const node of header.querySelectorAll('*')) {
        const text = (node.textContent || '').trim();
        if (node.children.length === 0 && /^(?:\\d+:)?\\d+:\\d{2}$/.test(text)) return text;
      }
      return null;
    })()`,
  );
  return lengthSeconds(text);
}

/** The length counts: shown, and higher a few seconds later. */
async function lengthCounts(side: Side, other: Side): Promise<number> {
  const shown: { first: number | null } = { first: null };
  await waitUntil(
    `${side.label}: the length is shown`,
    async () => (shown.first = await lengthOf(side, other)) !== null,
    MEDIA_WAIT,
  );
  await waitUntil(
    `${side.label}: the length counts`,
    async () => ((await lengthOf(side, other)) ?? 0) > (shown.first ?? 0),
    10_000,
  );
  return shown.first ?? 0;
}

/** The test build's word about its window (`--test-presence minimize|restore`: ShowWindow without activation). */
async function presenceSeam(side: ShellSide, what: 'minimize' | 'restore'): Promise<void> {
  const at = Date.now();
  await side.shell.second(['--test-presence', what]);
  await side.shell.waitFor('test.presence', (e) => e.t >= at && e.what === what, 10_000);
}

/**
 * The window off the screen (minimised or in the tray) for `seconds`, Playwright detached: every five seconds Edge
 * shows the shell's video and decodes its audio, the shell decodes the other's audio, its connections are up, the page
 * stays hidden; the length keeps counting over the whole time.
 */
async function awayFromScreen(
  shell: ShellSide,
  edge: EdgeSide,
  seconds: number,
  where: string,
): Promise<Record<string, unknown>> {
  const startLength = await lengthOf(shell, edge);
  const start = Date.now();
  const samples: Record<string, unknown>[] = [];
  while (Date.now() - start < seconds * 1000) {
    const shownBefore = await videoFrames(edge, shell.who.userId);
    const [edgeFlow, shellFlow] = await Promise.all([flowOver(edge, 5000), flowOver(shell, 5000)]);
    const shownAfter = await videoFrames(edge, shell.who.userId);
    const sample = {
      atS: Math.round((Date.now() - start) / 1000),
      edgeShowsShellFramesPerS:
        Math.round((((shownAfter?.frames ?? 0) - (shownBefore?.frames ?? 0)) / 5) * 10) / 10,
      edge: edgeFlow,
      shell: shellFlow,
      shellPage: await visibility(shell),
    };
    samples.push(sample);
    expect(
      sample.shellPage === 'hidden',
      `${where}: the page came back by itself: ${JSON.stringify(sample)}`,
    );
    expect(
      sample.edgeShowsShellFramesPerS >= 5 && edgeFlow.videoFramesDecoded >= 5,
      `${where}: the shell's video stalled: ${JSON.stringify(sample)}`,
    );
    expect(audioFlows(edgeFlow), `${where}: the shell's audio stalled: ${JSON.stringify(sample)}`);
    expect(
      audioFlows(shellFlow),
      `${where}: the shell stopped decoding the other's audio: ${JSON.stringify(sample)}`,
    );
    expect(
      shellFlow.connected > 0,
      `${where}: the shell's connections dropped: ${JSON.stringify(sample)}`,
    );
  }
  const away = (Date.now() - start) / 1000;
  const endLength = await lengthOf(shell, edge);
  expect(
    startLength !== null && endLength !== null && endLength - startLength >= away - 4,
    `${where}: the length did not keep counting: ${String(startLength)} -> ${String(endLength)} in ${away.toFixed(0)} s`,
  );
  return { seconds: Math.round(away), samples, length: { start: startLength, end: endLength } };
}

/** The window comes back (`show`): the picture of the other is there at once (within 5 s), the page visible. */
async function pictureBack(
  shell: ShellSide,
  edge: EdgeSide,
  show: () => Promise<void>,
): Promise<Record<string, unknown>> {
  const before = (await videoFrames(shell, edge.who.userId))?.frames ?? 0;
  const shownAt = Date.now();
  await show();
  const seen: { last: Shown | null } = { last: null };
  await waitUntil(
    'the picture is back',
    async () => {
      seen.last = await videoFrames(shell, edge.who.userId);
      return seen.last !== null && seen.last.width > 0 && seen.last.frames >= before + 5;
    },
    10_000,
  );
  const pictureBackMs = Date.now() - shownAt;
  expect(pictureBackMs <= 5000, `the picture came back only after ${String(pictureBackMs)} ms`);
  await waitUntil(
    'the page is visible again',
    async () => (await visibility(shell)) === 'visible',
    10_000,
  );
  return { pictureBackMs, shown: seen.last };
}

interface CallJson {
  readonly call: {
    readonly id: string;
    readonly state: string;
    readonly outcome?: string;
    readonly answeredAt?: string;
    readonly endedAt?: string;
    readonly participants?: { userId: string; state: string }[] | null;
  };
}

async function callOnServer(
  rig: CallRig,
  ordinal: number,
  callId: string,
): Promise<CallJson['call']> {
  const r = await rig.api(ordinal, `/api/v1/calls/${callId}`);
  expect(r.status === 200, `GET the call: ${String(r.status)}`);
  return (r.body as CallJson).call;
}

/**
 * What a page showed of the open conversation's timeline: its address, whether it is visible and online, the feed's
 * last rows (row key, seq, the call card's id), whether the list is at its end, and whether the card is anywhere in the
 * document. No message body.
 */
function timelineState(side: Side, callId: string): Promise<unknown> {
  const label = JSON.stringify(side.t.timeline('timelineLabel'));
  const card = JSON.stringify(`[data-call-card="${callId}"]`);
  return inPage(
    side,
    `(() => {
      const feeds = [...document.querySelectorAll('[role="feed"]')];
      const feed = feeds.find((f) => f.getAttribute('aria-label') === ${label}) || null;
      const box = (e) => { const r = e.getBoundingClientRect(); return { w: Math.round(r.width), h: Math.round(r.height) }; };
      const rows = feed === null ? [] : [...feed.querySelectorAll('[data-row]')];
      const scroller = feed === null ? null : feed.closest('[data-virtuoso-scroller]');
      const found = document.querySelector(${card});
      return {
        path: location.pathname,
        visibility: document.visibilityState,
        online: navigator.onLine,
        feeds: feeds.length,
        feed: feed === null ? null : box(feed),
        rowsDrawn: rows.length,
        lastRows: rows.slice(-8).map((r) => {
          const c = r.querySelector('[data-call-card]');
          return { row: r.getAttribute('data-row'), seq: r.getAttribute('data-seq'), card: c === null ? null : c.getAttribute('data-call-card'), ...box(r) };
        }),
        list: scroller === null ? null : {
          scrollTop: Math.round(scroller.scrollTop),
          height: scroller.clientHeight,
          scrollHeight: scroller.scrollHeight,
          atEnd: scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight <= 4,
        },
        cardInDocument: found === null ? null : { inFeed: feed !== null && feed.contains(found), ...box(found) },
      };
    })()`,
  ).catch((error: unknown) => ({ unreadable: String(error).slice(0, 200) }));
}

/** The conversation's last messages as the server holds them (id, seq, kind, the card's call, when): no body. */
async function serverTail(rig: CallRig, side: Side, conversationId: string): Promise<unknown> {
  const r = await rig
    .api(side.who.ordinal, `/api/v1/conversations/${conversationId}/messages?limit=5`)
    .catch((error: unknown) => ({ status: 0, body: String(error).slice(0, 200) }));
  const messages = (r.body as { messages?: Record<string, unknown>[] } | null)?.messages;
  if (r.status !== 200 || !Array.isArray(messages)) return { status: r.status };
  return messages.map((m) => ({
    id: m.id,
    seq: m.seq,
    kind: m.kind ?? 'MESSAGE_KIND_TEXT',
    callId: (m.call as { callId?: string } | undefined)?.callId,
    createdAt: m.createdAt,
  }));
}

/**
 * Waits for the call's card in the side's timeline; when it does not come, the failure says what the page held (its
 * timeline, its realtime connection's frames since the call began), what the server holds for the conversation, and
 * the side's requests about calls.
 */
async function cardShown(
  rig: CallRig,
  side: Side,
  callId: string,
  conversationId: string,
  since: number,
): Promise<void> {
  const started = Date.now();
  try {
    await timeline(side.page, side.t)
      .locator(`[data-call-card="${callId}"]`)
      .waitFor({ timeout: MEDIA_WAIT });
  } catch (error) {
    const evidence = {
      page: await timelineState(side, callId),
      server: await serverTail(rig, side, conversationId),
      // Times in ms from the wait's start (negative: before it).
      frames: side.frames
        .filter((n) => n.at >= since)
        .map(({ at, ...n }) => ({ atMs: at - started, ...n })),
      callRequests: side.requests
        .filter((q) => q.at >= since)
        .map((q) => ({
          atMs: q.at - started,
          method: q.method,
          path: q.path,
          status: q.status,
          failed: q.failed,
        })),
    };
    throw new Failure(
      `${side.label}: the card of call ${callId} was not shown in ${String(MEDIA_WAIT / 1000)} s: ${JSON.stringify(evidence)} (${String(error).split('\n')[0] ?? ''})`,
    );
  }
}

/** One hangs up; both see the end; the card is in both timelines; the server holds it completed; LiveKit lets go. */
async function hangUp(
  rig: CallRig,
  leaver: Side,
  other: Side,
  callId: string,
  conversationId: string,
): Promise<Record<string, unknown>> {
  const since = Date.now();
  const window = callWindow(leaver, other);
  await window.getByRole('button', { name: leaver.t.callKit('leave'), exact: true }).click();
  await window.waitFor({ state: 'hidden', timeout: MEDIA_WAIT });
  await other.page.getByText(other.t.calls('outEnded')).first().waitFor({ timeout: MEDIA_WAIT });
  for (const side of [leaver, other]) {
    // A person answered from the notification without opening the conversation: opened now to see the card.
    if (!side.page.url().includes(`/chat/${conversationId}`))
      await openChat(side, rig, conversationId);
    await cardShown(rig, side, callId, conversationId, since);
  }
  const held = await callOnServer(rig, leaver.who.ordinal, callId);
  expect(
    held.state === 'CALL_STATE_ENDED' &&
      held.outcome === 'CALL_OUTCOME_COMPLETED' &&
      held.answeredAt !== undefined,
    `the server's call: ${JSON.stringify(held)}`,
  );
  await waitUntil(
    'LiveKit lets the room go',
    async () => !(await rig.rooms()).includes(callId),
    60_000,
  );
  return { state: held.state, outcome: held.outcome };
}

/** The camera and microphone answers the shell's handler gave the node's page (K6): granted, never denied. */
function permissions(shell: Shell, origin: string): Record<string, unknown>[] {
  return lines(
    shell,
    'permission',
    0,
    (e) => e.device === 'camera' || e.device === 'microphone',
  ).map((e) => ({
    device: e.device,
    level: e.level,
    answer: e.answer,
    reason: e.reason,
    ours: e.origin === origin,
  }));
}

function expectGranted(shell: Shell, origin: string): Record<string, unknown>[] {
  const seen = permissions(shell, origin);
  for (const device of ['camera', 'microphone'])
    expect(
      seen.some(
        (p) =>
          p.device === device && p.level === 'webview' && p.answer === 'grant' && p.ours === true,
      ),
      `the shell's handler did not grant the ${device} to the node: ${JSON.stringify(seen)}`,
    );
  expect(
    seen.every((p) => p.answer === 'grant'),
    `the shell refused a device to the node's page: ${JSON.stringify(seen)}`,
  );
  return seen;
}

/** Nothing of ours was put on screen or in front: no show but the off-screen test shows, no foreground asked. */
function expectNothingShown(shell: Shell): void {
  const shown = lines(shell, 'window.shown');
  const refused = lines(shell, 'window.show-refused');
  expect(
    shown.length === 0 && refused.length === 0,
    `a show of the window: ${JSON.stringify({ shown, refused })}`,
  );
}

/** Starts the pair, the conversation and runs `body`; always closes Edge and quits the shell. */
async function withPair<T>(
  rig: CallRig,
  name: string,
  pair: readonly [number, number],
  extra: readonly string[],
  body: (shell: ShellSide, edge: EdgeSide, conversationId: string) => Promise<T>,
): Promise<T> {
  const short = {
    'call-real': 'k1',
    'call-tray': 'k2',
    'call-quit': 'k3',
    'call-update': 'k4',
    'call-second': 'k5',
    'call-front': 'k6',
    'call-crash': 'k7',
  }[name];
  // Told only when the scenario fails (rig/device-record.ts); the shell's until its first detachment (tray).
  const devices: DeviceEvent[] = [];
  const edge = await inEdge(rig, pair[1], fresh(`${short ?? name}e`), devices);
  try {
    const shell = await inShell(rig, name, fresh(short ?? name), pair[0], devices, extra);
    try {
      await expectNoQuestion(shell.shell);
      const conversationId = await startDirectChat(edge.page, edge.t, shell.who.displayName);
      await send(edge.page, edge.t, 'Seni bir dakikalığına arıyorum.');
      const result = await body(shell, edge, conversationId);
      await expectNoQuestion(shell.shell);
      if (shell.observer !== null) await reattach(shell);
      for (const g of [...shell.guards, ...edge.guards]) g.check();
      return result;
    } finally {
      await shell.browser?.close().catch(() => undefined);
      shell.observer?.close();
      await shell.shell.quit();
    }
  } catch (error) {
    for (const line of deviceLines(devices))
      console.info(`[${name}] devices before the failure: ${line}`);
    throw error;
  } finally {
    await edge.context.close().catch(() => undefined);
  }
}

/** The shell calls from its open conversation, Edge answers in its page, both turn their camera on. */
async function shellCalls(
  rig: CallRig,
  shell: ShellSide,
  edge: EdgeSide,
  conversationId: string,
): Promise<string> {
  await openChat(shell, rig, conversationId);
  const callId = await startCall(shell, conversationId);
  await answerInPage(edge, shell);
  await cameraOn(shell, edge);
  await cameraOn(edge, shell);
  return callId;
}

/** P48's grace: a seat whose media left is found left after this unless a new media session of the seat joins. */
const P48_GRACE_MS = 45_000;
/** How long after the reload the seat must visibly stay (well inside the grace). */
const SEAT_KEPT_MS = 10_000;

/**
 * The page reloaded during the call (DevTools' reload, standing for the person's F5, which WebView2 allows; not
 * something the shell does). A media departure is not a leave (P48): for SEAT_KEPT_MS the call stays active on the
 * server, the shell's seat is not left and Edge stays in the call (it sees the other side's media go). The reloaded
 * page takes its seat back by itself (P52 a): a join, its window in the call, the microphone as it was when the page
 * went (on: the call was answered with it on and nobody muted it) and the camera off; then media both ways, and Edge
 * hangs up. A seat that lapses instead fails the step.
 */
async function reloadDuringCall(
  rig: CallRig,
  shell: ShellSide,
  edge: EdgeSide,
  callId: string,
  conversationId: string,
): Promise<Record<string, unknown>> {
  const reloadAt = Date.now();
  await shell.page.reload();
  await shell.shell.waitFor('bridge.hello', (e) => e.t >= reloadAt, 30_000);
  const shellSeat = (call: CallJson['call']) =>
    call.participants?.find((p) => p.userId === shell.who.userId)?.state;
  const sinceReload = () =>
    shell.requests.filter((q) => q.at >= reloadAt).map((q) => `${q.method} ${q.path}`);

  // The seat is kept.
  while (Date.now() - reloadAt < SEAT_KEPT_MS) {
    const call = await callOnServer(rig, edge.who.ordinal, callId);
    const edgeInCall = await callWindow(edge, shell).isVisible();
    if (
      call.state === 'CALL_STATE_ENDED' ||
      shellSeat(call) === 'CALL_PARTICIPANT_STATE_LEFT' ||
      !edgeInCall
    )
      throw new Failure(
        `after the reload the seat was not kept (P48): ${JSON.stringify({
          afterMs: Date.now() - reloadAt,
          state: call.state,
          outcome: call.outcome,
          seats: call.participants?.map((p) => p.state),
          edgeInCall,
        })}`,
      );
    if (
      sinceReload().some((q) => q.startsWith('POST ') && q.endsWith(`/calls/${callId}/join`)) &&
      shellSeat(call) === 'CALL_PARTICIPANT_STATE_JOINED' &&
      (await callWindow(shell, edge).isVisible())
    )
      break;
    await sleep(500);
  }

  // Back in the call by itself, well within the grace.
  let backAfterMs = 0;
  await waitUntil(
    'after the reload: the page takes its seat back',
    async () => {
      const call = await callOnServer(rig, edge.who.ordinal, callId);
      if (shellSeat(call) === 'CALL_PARTICIPANT_STATE_LEFT' || call.state === 'CALL_STATE_ENDED')
        throw new Failure(
          `the seat lapsed ${String(Date.now() - reloadAt)} ms after the reload instead of being taken back`,
        );
      const back =
        sinceReload().some((q) => q.startsWith('POST ') && q.endsWith(`/calls/${callId}/join`)) &&
        shellSeat(call) === 'CALL_PARTICIPANT_STATE_JOINED' &&
        (await callWindow(shell, edge).isVisible());
      if (back) backAfterMs = Date.now() - reloadAt;
      return back;
    },
    P48_GRACE_MS,
  );
  const window = callWindow(shell, edge);
  const microphone = window.getByRole('button', {
    name: shell.t.callKit('microphone'),
    exact: true,
  });
  await waitUntil(
    'after the reload: the microphone is on, as the page left it',
    async () => (await microphone.getAttribute('aria-pressed')) === 'true',
    MEDIA_WAIT,
  );
  // The camera comes back off (P52 a): the person turns it on again.
  await cameraOn(shell, edge);
  const result: Record<string, unknown> = {
    outcome: 'came back',
    backAfterMs,
    shellRequests: sinceReload(),
  };
  result.media = await bothWays(shell, edge, 'after the reload');
  result.end = await hangUp(rig, edge, shell, callId, conversationId);
  return result;
}

/**
 * How long after the shell's page process failed the media server may take to close the dead page's session before
 * the scenario says it never did: it closes it when its own timeout for a silent peer runs out (about 20 s, measured
 * with LiveKit 1.14.0; the web flow D10 reads the same line), and it posts the departure to the node at that moment.
 */
const REPORT_WAIT_MS = 60_000;
/**
 * The latest a correct node finds the seat left after the media server's report (P48): the 45 s; the reconciliation
 * chain's gap from one pass's end to the next being due (30 s, CallReconcilePass.IntervalSeconds) and a node's poll to
 * claim it (2 s); and twice a pass's whole budget (25 s): the pass that just missed the 45 s can run that long before
 * the gap starts, and the pass that judges finds the seat left in its last step, after the node step's share. The
 * protocol's 45–75 s holds on a healthy node; this is the bound a slow runner cannot break without a broken rule (the
 * web flow D10 pins the tight one). A seat that never ends fails here.
 */
const LATEST_AFTER_REPORT_MS = P48_GRACE_MS + 30_000 + 2_000 + 2 * 25_000;
/** After that bound, how long the other side has to see the 1:1 call's end. */
const SEEN_MARGIN_MS = 15_000;

/**
 * When the media server closed `identity`'s session in room `room` (a call's room is named by its id), from its own
 * log in the rig's folder (only the line's time and its reason are read): the first such line at or after `since`
 * whose reason is the silent peer's timeout, as D10 reads it. A closing line of another reason (a signal close, a
 * resume) would be an earlier reference point and would loosen the floor and tighten the ceiling, so it is skipped.
 */
function sessionClosed(
  rig: CallRig,
  room: string,
  identity: string,
  since: number,
): { at: number; reason: string } | null {
  let log: string;
  try {
    log = readFileSync(join(rig.runDir, MEDIA_LIVEKIT_FOLDER, 'livekit.log'), 'utf8');
  } catch {
    return null;
  }
  for (const line of log.split('\n')) {
    if (
      !line.includes('participant closing') ||
      !line.includes(`"participant": "${identity}"`) ||
      !line.includes(`"room": "${room}"`) ||
      !line.includes('PEER_CONNECTION_DISCONNECTED')
    )
      continue;
    // `Z` on a runner set to UTC, a numeric offset elsewhere: the web rig's reader (shared with D10) takes both.
    const at = liveKitLineTime(line);
    if (at === undefined || at < since) continue;
    return { at, reason: /"reason": "([A-Z_]+)"/.exec(line)?.[1] ?? 'unknown' };
  }
  return null;
}

/**
 * The shell's page process fails during a call (m5-shell-crash-reload; DevTools' `Page.crash` on the shell's page, over
 * a connection of our own: Playwright is off for it). The shell loads the page again by itself (crash.rs); the page
 * that comes back does not take the seat back by itself (P55: it writes what it needs for that only when it leaves in
 * order), so it must not ask to join. The dead page's media session is a media departure, not a leave (P48): the seat
 * waits 45 s from the media server's report of the session gone (read from its log, as D10 does) and is then found
 * left. Asserted: the seat is not left before the report plus 45 s (for a 1:1 call from the server's own end time, for
 * a meeting from the first poll that sees it left, which can only be later than the truth) and is left by
 * LATEST_AFTER_REPORT_MS; a 1:1 call then ends as completed and the other side sees the end (`oneToOne`; the band or
 * the call's card must also have been shown), a meeting goes on. Recorded, with times from the failure: the page's
 * return and path, what the person sees, the report, the seat, the call's end, and for a 1:1 call when the other side
 * read that the connection dropped and when it saw the end.
 */
async function crashInCall(
  rig: CallRig,
  shell: ShellSide,
  other: Side,
  callId: string,
  stillThere: () => Promise<boolean>,
  oneToOne: boolean,
): Promise<Record<string, unknown>> {
  await detach(shell);
  const observer = shell.observer;
  if (observer === null) throw new Failure('no connection to the shell page');
  const crashAt = Date.now();
  void observer.send('Page.crash').catch(() => undefined);
  const failed = await shell.shell.waitFor(
    'webview.process-failed',
    (e) => e.t >= crashAt && e.page === 'renderer',
    15_000,
  );
  observer.close();
  shell.observer = null;
  const hello = await shell.shell.waitFor('bridge.hello', (e) => e.t >= crashAt, 30_000);
  shell.observer = await Observer.open(shell.port, rig.nodeUrl);
  await reattach(shell);
  const since = (t: number) => Math.round(t - crashAt);
  const seat = (call: CallJson['call']) =>
    call.participants?.find((p) => p.userId === shell.who.userId)?.state;
  const seen: Record<string, number | string | null> = {
    pageBackMs: since(hello.t),
    reportMs: null,
    reportReason: null,
    seatLeftMs: null,
    seatLeftAfterReportMs: null,
    callEndedMs: null,
    endedAfterReportMs: null,
    otherToldDroppedMs: null,
    otherLeftCallMs: null,
    shownFirst: null,
    shownFirstMs: null,
  };
  const shown = async (): Promise<string | null> => {
    if (await shell.page.locator(`[data-call-card="${callId}"]`).isVisible()) return 'card';
    if (await shell.page.locator('[data-call-window="check"]').isVisible())
      return 'check before joining';
    const band = shell.page.locator('[data-call-band]');
    if (await band.isVisible()) return `band: ${(await band.innerText()).replace(/\s+/g, ' ')}`;
    return null;
  };
  const dropped = callWindow(other, shell).locator('[data-call-dropped]');
  let report: { at: number; reason: string } | null = null;
  let seatLeftAt: number | null = null;
  let last: CallJson['call'] | null = null;
  const done = () =>
    seatLeftAt !== null &&
    (!oneToOne ||
      (seen.callEndedMs !== null && seen.otherLeftCallMs !== null && seen.shownFirst !== null));
  for (;;) {
    const now = Date.now();
    const deadline =
      report === null
        ? crashAt + REPORT_WAIT_MS
        : report.at + LATEST_AFTER_REPORT_MS + SEEN_MARGIN_MS;
    if (done() || now > deadline) break;
    const call = await callOnServer(rig, other.who.ordinal, callId);
    last = call;
    // Stamped after the answer came: what it shows happened before this moment, never after it.
    const polled = Date.now();
    report ??= sessionClosed(rig, callId, shell.who.userId, crashAt);
    if (seatLeftAt === null && seat(call) === 'CALL_PARTICIPANT_STATE_LEFT') {
      seatLeftAt = polled;
      seen.seatLeftMs = since(polled);
    }
    if (seen.callEndedMs === null && call.state === 'CALL_STATE_ENDED') {
      seen.callEndedMs = since(polled);
    }
    if (oneToOne && seen.otherToldDroppedMs === null && (await dropped.isVisible()))
      seen.otherToldDroppedMs = since(polled);
    if (seen.otherLeftCallMs === null && !(await stillThere()))
      seen.otherLeftCallMs = since(polled);
    if (seen.shownFirst === null) {
      const what = await shown();
      if (what !== null) {
        seen.shownFirst = what;
        seen.shownFirstMs = since(polled);
      }
    }
    await sleep(500);
  }
  // The seat may have gone with the report's line not yet read: once more.
  report ??= sessionClosed(rig, callId, shell.who.userId, crashAt);
  const joins = shell.requests.filter(
    (q) => q.at >= crashAt && q.method === 'POST' && q.path.endsWith(`/calls/${callId}/join`),
  );
  expect(
    joins.length === 0,
    `the page that came back joined the call by itself: ${JSON.stringify(joins)}`,
  );
  if (report !== null) {
    seen.reportMs = since(report.at);
    seen.reportReason = report.reason;
  }
  if (seatLeftAt !== null && report !== null)
    seen.seatLeftAfterReportMs = Math.round(seatLeftAt - report.at);
  const endedAt = last?.endedAt === undefined ? Number.NaN : Date.parse(last.endedAt);
  if (report !== null && Number.isFinite(endedAt))
    seen.endedAfterReportMs = Math.round(endedAt - report.at);
  const summary = JSON.stringify(seen);
  expect(
    report !== null,
    `the media server did not close the dead page's session within ${String(REPORT_WAIT_MS)} ms of the failure (the seat ${seatLeftAt === null ? 'stayed' : 'was found left'}): ${summary}`,
  );
  expect(
    seatLeftAt !== null,
    `the seat was not found left within ${String(LATEST_AFTER_REPORT_MS)} ms of the media server's report: ${summary}`,
  );
  // A poll sees the seat left only after it went: a seat seen left before the 45 s went before them.
  expect(
    seatLeftAt - report.at >= P48_GRACE_MS,
    `the seat was found left before it waited ${String(P48_GRACE_MS)} ms from the media server's report: ${summary}`,
  );
  expect(
    seatLeftAt - report.at <= LATEST_AFTER_REPORT_MS,
    `the seat was found left later than ${String(LATEST_AFTER_REPORT_MS)} ms after the media server's report: ${summary}`,
  );
  if (oneToOne) {
    expect(
      last?.state === 'CALL_STATE_ENDED' && last.outcome === 'CALL_OUTCOME_COMPLETED',
      `the 1:1 call did not end as completed when the seat was found left (${String(last?.state)}, ${String(last?.outcome)}): ${summary}`,
    );
    expect(
      endedAt - report.at >= P48_GRACE_MS && endedAt - report.at <= LATEST_AFTER_REPORT_MS,
      `the 1:1 call's end on the server is outside ${String(P48_GRACE_MS)}–${String(LATEST_AFTER_REPORT_MS)} ms after the media server's report: ${summary}`,
    );
    expect(seen.otherLeftCallMs !== null, `the other side did not see the call end: ${summary}`);
    expect(seen.shownFirst !== null, 'the page that came back shows neither the band nor the card');
  } else {
    expect(
      last?.state !== 'CALL_STATE_ENDED',
      `the meeting ended when the shell's seat was found left: ${summary}`,
    );
  }
  return {
    crashAt,
    ...seen,
    pagePath: new URL(shell.page.url()).pathname,
    reason: failed.reason,
    shownAtEnd: await shown(),
    seats: last?.participants?.map((p) =>
      p.userId === shell.who.userId ? `shell ${p.state}` : p.state,
    ),
    callState: last?.state,
    outcome: last?.outcome,
  };
}

/** A meeting by link, created over the API by `ordinal` (its host); its id and link. */
async function createMeeting(
  rig: CallRig,
  ordinal: number,
  title: string,
): Promise<{ id: string; link: string }> {
  const r = await fetch(`${rig.nodeUrl}/api/v1/meetings`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${rig.token(ordinal)}`, 'content-type': 'application/json' },
    body: JSON.stringify({ requestId: randomUUID(), title, webinar: false }),
  });
  expect(r.status < 300, `creating the meeting: ${String(r.status)}`);
  const { call } = (await r.json()) as { call: { id: string; secret?: string } };
  if (call.secret === undefined) throw new Failure('the meeting carries no secret');
  return { id: call.id, link: `${rig.nodeUrl}/meet/${call.id}#${call.secret}` };
}

/** Opens the meeting's link and joins past the check before joining. */
async function joinMeeting(side: Side, link: string, title: string): Promise<void> {
  await side.page.goto(link);
  const check = side.page.locator('[data-call-window="check"]');
  await check.waitFor({ timeout: MEDIA_WAIT });
  await check.getByRole('button', { name: side.t.callRoom('checkJoin'), exact: true }).click();
  await side.page
    .getByRole('region', { name: side.t.callRoom('windowLabel', { name: title }) })
    .locator('[data-meeting]')
    .waitFor({ timeout: MEDIA_WAIT });
}

export const callScenarios: Record<string, Scenario> = {
  /**
   * A call both ways between the shell and a browser. Edge calls the shell's person while the window is hidden (the
   * application in the tray): the shell rings (its notification recorded, the page silent), Windows' press on Answer
   * is a second launch, the window is then shown off-screen as the person's show would show it; both decode the other's
   * video and audio; the length counts; the shell hangs up; both see the end and the card; the server holds the call
   * completed and LiveKit lets its room go. Then the shell calls and Edge answers in its page, and Edge hangs up.
   */
  async 'call-real'(ctx) {
    const rig = need(ctx);
    return withPair(rig, 'call-real', PEOPLE.real, [], async (shell, edge, conversationId) => {
      const r: Record<string, unknown> = {};
      // 1. Edge calls; the window is in the tray (shown off-screen, then closed as the person closes it: the page is
      // hidden, as in the product; a test build that was never shown keeps its page visible).
      await showOffScreen(shell.shell);
      await detach(shell);
      await toTray(shell);
      const hiddenAtRing = await visibility(shell);
      const since = Date.now();
      await openChat(edge, rig, conversationId);
      const first = await startCall(edge, conversationId);
      const decided = await shell.shell.waitFor(
        'ring.decided',
        (e) => e.callId === first,
        MEDIA_WAIT,
      );
      expect(
        decided.owner === 'shell',
        `who rings with the window hidden: ${JSON.stringify(decided)}`,
      );
      const raised = await shell.shell.waitFor('seam.ring', (e) => e.tag === first, 10_000);
      expect(
        raised.buttons === 2 &&
          raised.group === 'calls' &&
          String(raised.xml).includes('incomingCall'),
        `the recorded notification: ${JSON.stringify({ ...raised, xml: undefined })}`,
      );
      // The caller's name reaches only the recorded notification's XML (P26 and the log rule).
      const named = shell.shell
        .entries()
        .filter((e) => e.kind !== 'seam.ring' && JSON.stringify(e).includes(edge.who.displayName));
      expect(named.length === 0, `the caller's name in the shell's log: ${JSON.stringify(named)}`);
      const pressedAt = Date.now();
      await shell.shell.second(['--test-toast-activate', `call=${first}&action=answer`]);
      await shell.shell.waitFor(
        'ring.action',
        (e) => e.callId === first && e.action === 'answer',
        15_000,
      );
      const show = await shell.shell.waitFor(
        'window.show-suppressed',
        (e) => e.t >= pressedAt,
        10_000,
      );
      expect(show.activate === true, `Answer is the person's act: ${JSON.stringify(show)}`);
      // Here the person's show is suppressed (`--test-hidden`); the window is shown off-screen in its place.
      await showOffScreen(shell.shell);
      await waitUntil(
        'the page is visible again',
        async () => (await visibility(shell)) === 'visible',
        10_000,
      );
      await reattach(shell);
      await cameraOn(shell, edge);
      await cameraOn(edge, shell);
      r.first = {
        callId: first,
        pageAtRing: hiddenAtRing,
        ring: { owner: decided.owner, reason: decided.reason, video: decided.video },
        media: await bothWays(shell, edge, 'Edge calls'),
        lengthAt: await lengthCounts(shell, edge),
        liveKitHasRoom: (await rig.rooms()).includes(first),
        liveKitBeyondLoopback: await rig.outside(),
      };
      expect(
        (r.first as { liveKitHasRoom: boolean }).liveKitHasRoom,
        'LiveKit has no room for the call',
      );
      expect(
        (r.first as { liveKitBeyondLoopback: string[] }).liveKitBeyondLoopback.length === 0,
        'LiveKit beyond loopback',
      );
      (r.first as Record<string, unknown>).end = await hangUp(
        rig,
        shell,
        edge,
        first,
        conversationId,
      );
      const ended = lines(shell.shell, 'ring.ended', since, (e) => e.callId === first);
      expect(ended.length > 0, 'the shell was never told the ring ended');

      // 2. The shell calls; Edge answers in its page; Edge hangs up.
      const secondSince = Date.now();
      const second = await shellCalls(rig, shell, edge, conversationId);
      r.second = {
        callId: second,
        media: await bothWays(shell, edge, 'the shell calls'),
        lengthAt: await lengthCounts(shell, edge),
      };
      (r.second as Record<string, unknown>).end = await hangUp(
        rig,
        edge,
        shell,
        second,
        conversationId,
      );
      expect(
        lines(shell.shell, 'seam.ring', secondSince).length === 0,
        "the caller's own shell raised a ring notification",
      );
      r.permissions = expectGranted(shell.shell, rig.nodeUrl);
      expectNothingShown(shell.shell);
      return r;
    });
  },

  /**
   * The page's own ring in the shell (a runner only: the window really on screen and active, OWN_DESKTOP): Edge calls,
   * the shell's ring is the page's (`ring.decided` `page`, reason `active`, no notification recorded), the person
   * presses Answer in the page's ring box inside WebView2, both turn their camera on and decode the other both ways,
   * the shell hangs up. On this machine the window never comes on screen nor in front, so the scenario is skipped with
   * one line and starts nothing; it has not run anywhere yet (m5-ci-media runs it on the runner).
   */
  async 'call-front'(ctx) {
    if (!OWN_DESKTOP)
      return {
        skipped:
          'needs a window on screen and in front (the CI runner, DESKTOP_REAL_FOCUS=1); this machine is not a desktop of the harness',
      };
    const rig = need(ctx);
    return withPair(rig, 'call-front', PEOPLE.front, [], async (shell, edge, conversationId) => {
      const shownAt = Date.now();
      await shell.shell.second(['--test-show']);
      await shell.shell.waitFor('test.shown', (e) => e.t >= shownAt);
      // The foreground as the test build is told it (ring-front does the same): no input is synthesised.
      await shell.shell.second(['--test-presence', 'foreground']);
      await shell.shell.waitFor('presence', (e) => e.t >= shownAt && e.active === true, 15_000);
      const since = Date.now();
      await openChat(edge, rig, conversationId);
      const callId = await startCall(edge, conversationId);
      const decided = await shell.shell.waitFor(
        'ring.decided',
        (e) => e.callId === callId,
        MEDIA_WAIT,
      );
      expect(
        decided.owner === 'page' && decided.reason === 'active',
        `who rings with the window in front: ${JSON.stringify(decided)}`,
      );
      await answerInPage(shell, edge);
      await cameraOn(shell, edge);
      await cameraOn(edge, shell);
      const r: Record<string, unknown> = {
        callId,
        ring: { owner: decided.owner, reason: decided.reason },
        media: await bothWays(shell, edge, 'answered in the page'),
        lengthAt: await lengthCounts(shell, edge),
      };
      expect(
        lines(shell.shell, 'seam.ring', since).length === 0,
        "a notification beside the page's ring",
      );
      r.end = await hangUp(rig, shell, edge, callId, conversationId);
      r.permissions = expectGranted(shell.shell, rig.nodeUrl);
      return r;
    });
  },

  /**
   * The window minimised, then in the tray, during the call (T14 f): in each the other side keeps decoding the shell's
   * video and audio, the shell keeps decoding the other's audio (its video is not drawn there and may stop: T14 f
   * accepts it), the connections stay up, the page stays hidden and the length keeps counting; when the window comes
   * back the picture is there at once. Minimised through the test build's own seam (`--test-presence minimize`, then
   * `restore`: ShowWindow without activation, the window off every monitor), the tray as the person closes it.
   */
  async 'call-tray'(ctx) {
    const rig = need(ctx);
    return withPair(rig, 'call-tray', PEOPLE.tray, [], async (shell, edge, conversationId) => {
      await showOffScreen(shell.shell);
      const callId = await shellCalls(rig, shell, edge, conversationId);
      const r: Record<string, unknown> = {
        callId,
        before: await bothWays(shell, edge, 'before the tray'),
      };
      r.visibleShell = await flowOver(shell, 5000);
      await lengthCounts(shell, edge);

      // Minimised.
      await detach(shell);
      await presenceSeam(shell, 'minimize');
      await waitUntil(
        'the page is hidden while minimised',
        async () => (await visibility(shell)) === 'hidden',
        10_000,
      );
      const minimised = await awayFromScreen(shell, edge, MINIMISED_SECONDS, 'minimised');
      const fromMinimised = await pictureBack(shell, edge, () => presenceSeam(shell, 'restore'));
      r.minimised = { ...minimised, back: fromMinimised };
      await reattach(shell);
      r.afterMinimised = await bothWays(shell, edge, 'after the minimised window');

      // The tray.
      await detach(shell);
      const answer = await toTray(shell);
      const tray = await awayFromScreen(shell, edge, TRAY_SECONDS, 'in the tray');
      const fromTray = await pictureBack(shell, edge, () => showOffScreen(shell.shell));
      r.tray = { closeMainWindow: answer, ...tray };
      await reattach(shell);
      r.back = { ...fromTray, after: await bothWays(shell, edge, 'after the tray') };
      r.end = await hangUp(rig, edge, shell, callId, conversationId);
      expectNothingShown(shell.shell);
      return r;
    });
  },

  /**
   * The tray's Quit during the real call asks once; "leave" really leaves: the page's leave goes out and is answered
   * with success before the process ends, the other side sees the call end, the server holds the shell's seat as left
   * and the call completed, ended before the process was gone (not found lost later by the media side).
   */
  async 'call-quit'(ctx) {
    const rig = need(ctx);
    return withPair(rig, 'call-quit', PEOPLE.quit, [], async (shell, edge, conversationId) => {
      await showOffScreen(shell.shell);
      const callId = await shellCalls(rig, shell, edge, conversationId);
      const media = await bothWays(shell, edge, 'before the quit');
      await shell.shell.second(['--test-quit-answer', 'yes']);
      const quitAt = Date.now();
      await shell.shell.second(['--test-tray-item', 'quit']);
      const prompt = await shell.shell.waitFor('seam.prompt', (e) => e.t >= quitAt, 10_000);
      expect(
        prompt.question === 'quit-in-call' && prompt.answer === true,
        `the tray's question: ${JSON.stringify(prompt)}`,
      );
      await waitUntil('the shell exited', () => shell.shell.exitCode() !== null, 20_000);
      const exit = lines(shell.shell, 'process.exit', quitAt)[0];
      const told = lines(shell.shell, 'call.leave-told', quitAt)[0];
      expect(
        exit !== undefined && told !== undefined && told.t < exit.t,
        'the page was not told to leave before the exit',
      );
      expect(lines(shell.shell, 'seam.prompt').length === 1, 'asked more than once');
      const leave = shell.requests.find(
        (q) => q.method === 'POST' && q.path === `/api/v1/calls/${callId}/leave` && q.at >= quitAt,
      );
      expect(
        leave !== undefined && leave.at <= exit.t,
        `the page's leave did not go out before the exit: ${JSON.stringify(shell.requests.slice(-5))}`,
      );
      // Answered, with success, before the process ended: without this the media's departure alone (the shell's
      // exit closes the media connection) would leave the same server state behind, and a leave cut off by the exit
      // or refused would pass. The answer's time is when the harness saw it (never earlier than the page did).
      expect(
        leave.status !== undefined &&
          leave.status >= 200 &&
          leave.status < 300 &&
          leave.answeredAt !== undefined &&
          leave.answeredAt <= exit.t,
        `the page's leave was not answered with success before the exit: ${JSON.stringify({ ...leave, exit: exit.t })}`,
      );
      await edge.page.getByText(edge.t.calls('outEnded')).first().waitFor({ timeout: MEDIA_WAIT });
      const edgeSawEndMs = Date.now() - quitAt;
      const held = await callOnServer(rig, edge.who.ordinal, callId);
      const seat = held.participants?.find((p) => p.userId === shell.who.userId);
      expect(
        held.state === 'CALL_STATE_ENDED' &&
          held.outcome === 'CALL_OUTCOME_COMPLETED' &&
          seat?.state === 'CALL_PARTICIPANT_STATE_LEFT',
        `the server's call: ${JSON.stringify(held)}`,
      );
      const endedAt = Date.parse(held.endedAt ?? '');
      expect(
        Number.isFinite(endedAt) && endedAt <= exit.t + 1000,
        `the call ended only after the process was gone (lost, not left): ended ${String(held.endedAt)}, exit ${new Date(exit.t).toISOString()}`,
      );
      expect(
        edgeSawEndMs <= 10_000,
        `the other side saw the person go only after ${String(edgeSawEndMs)} ms`,
      );
      await waitUntil(
        'LiveKit lets the room go',
        async () => !(await rig.rooms()).includes(callId),
        60_000,
      );
      expectNothingShown(shell.shell);
      return {
        callId,
        media,
        prompt: { question: prompt.question, answer: prompt.answer },
        leaveToldBeforeExitMs: Math.round(exit.t - told.t),
        leaveRequestBeforeExitMs: Math.round(exit.t - leave.at),
        leaveStatus: leave.status,
        leaveAnsweredBeforeExitMs: Math.round(exit.t - leave.answeredAt),
        quitToExitMs: Math.round(exit.t - quitAt),
        serverEndedBeforeExitMs: Math.round(exit.t - endedAt),
        edgeSawEndMs,
        seat: seat.state,
        outcome: held.outcome,
      };
    });
  },

  /**
   * An update that arrives during the real call waits (the page itself reports the call as work in hand: nothing is
   * set by the harness) and is handed over once the call has ended; the media keeps flowing while it waits.
   */
  async 'call-update'(ctx) {
    const rig = need(ctx);
    const key = makeKey();
    const [major, minor] = shellVersion().split('.').map(Number);
    const version = `${String(major)}.${String((minor ?? 0) + 1)}.0`;
    const bytes = Buffer.from(
      createHash('sha256').update(randomBytes(16)).digest('hex').repeat(2048),
    );
    const files = fresh('k4f');
    const envelopePath = join(files, 'envelope.json');
    const packagePath = join(files, `package-${version}.bin`);
    writeFileSync(
      envelopePath,
      envelope(key, manifest(1, { version, bytes, publishedAt: new Date().toISOString() })).file,
    );
    writeFileSync(packagePath, bytes);
    const published = await rig.cli(
      ['updates', 'publish', '--envelope', envelopePath, '--package', packagePath],
      [`Yanki:Updates:TrustedKeyIds:0=${key.keyId}`],
    );
    expect(published.code === 0, `yanki updates publish failed:\n${published.output}`);
    const args = [
      '--test-update-key',
      key.spki.toString('base64'),
      '--test-update-first-look-ms',
      '3600000',
      '--test-update-install-kind',
      'user',
      '--test-update-trust-package',
      '--test-update-pending-poll-ms',
      '1000',
    ];
    return withPair(
      rig,
      'call-update',
      PEOPLE.update,
      args,
      async (shell, edge, conversationId) => {
        await showOffScreen(shell.shell);
        const callId = await shellCalls(rig, shell, edge, conversationId);
        await bothWays(shell, edge, 'before the update');
        const inCall = await shell.shell.waitFor('call.in-call', (e) => e.inCall === true, 10_000);
        const lookAt = Date.now();
        const look = await invoke(shell.page, 'desktop_update_check');
        expect(look.ok, `desktop_update_check: ${String(look.error)}`);
        const postponed = await shell.shell.waitFor(
          'update.postponed',
          (e) => e.t >= lookAt,
          90_000,
        );
        await sleep(5000);
        expect(
          lines(shell.shell, 'update.installer-recorded').length === 0,
          'handed over during the call',
        );
        const during = await bothWays(shell, edge, 'while the update waits');
        expect(
          lines(shell.shell, 'update.installer-recorded').length === 0 &&
            shell.shell.exitCode() === null,
          'handed over during the call',
        );
        const endAt = Date.now();
        const end = await hangUp(rig, edge, shell, callId, conversationId);
        const out = await shell.shell.waitFor(
          'call.in-call',
          (e) => e.t >= endAt && e.inCall === false,
          30_000,
        );
        const ended = await shell.shell.waitFor(
          'update.postpone-ended',
          (e) => e.t >= endAt,
          60_000,
        );
        const handed = await shell.shell.waitFor(
          'update.installer-recorded',
          (e) => e.t >= endAt,
          60_000,
        );
        await waitUntil(
          'the shell exited after the hand-over',
          () => shell.shell.exitCode() !== null,
          30_000,
        );
        expect(ended.reason === 'work done', `ended: ${JSON.stringify(ended)}`);
        expect(handed.t >= out.t, 'handed over before the page said the call was over');
        expectNothingShown(shell.shell);
        return {
          callId,
          version,
          inCallBeforeLookMs: Math.round(lookAt - inCall.t),
          postponed: postponed.reason,
          during,
          end,
          heldMs: ended.heldMs,
          handedOverAfterCallEndedMs: Math.round(handed.t - out.t),
        };
      },
    );
  },

  /**
   * What the shell does to its page during the call. A second start (the person starting the application again) and a
   * second start with a link into the conversation reach the running shell and disturb nothing: no new document, no new
   * media connection, the seat stays, media flows both ways. The shell itself never reloads the page during a call
   * (README, "Gerçek arama"); a reload by the person (F5, which WebView2 allows) is a media departure, which P48 says is
   * not a leave: the step `reload` expects the seat kept and the reloaded page back in the call by itself (P52 a).
   */
  async 'call-second'(ctx) {
    const rig = need(ctx);
    return withPair(rig, 'call-second', PEOPLE.second, [], async (shell, edge, conversationId) => {
      await showOffScreen(shell.shell);
      const callId = await shellCalls(rig, shell, edge, conversationId);
      await bothWays(shell, edge, 'before the second start');
      const documents: number[] = [];
      shell.page.on('load', () => documents.push(Date.now()));
      const mediaSockets: number[] = [];
      shell.page.on('websocket', (socket) => {
        if (new URL(socket.url()).pathname.startsWith('/media/')) mediaSockets.push(Date.now());
      });
      const seated = async () =>
        (await callOnServer(rig, edge.who.ordinal, callId)).participants?.find(
          (p) => p.userId === shell.who.userId,
        )?.state;
      const r: Record<string, unknown> = { callId };
      const steps: [string, string[]][] = [
        ['second start', []],
        ['second start with a link', ['--open-link', `yanki://chat/${conversationId}`]],
      ];
      for (const [label, extra] of steps) {
        const at = Date.now();
        const code = await shell.shell.second(extra);
        const second = await shell.shell.waitFor('instance.second', (e) => e.t >= at, 10_000);
        const show = await shell.shell.waitFor('window.show-suppressed', (e) => e.t >= at, 10_000);
        await sleep(3000);
        // Opening a conversation is a navigation inside the application, which minimises the call window to its
        // strip by design (CallRoom.tsx): the call goes on, the shell's page no longer draws the other's video.
        const minimised = await inPage<boolean>(
          shell,
          '!!document.querySelector(\'[data-call-window="minimised"]\')',
        );
        const media = minimised
          ? {
              'edge shows': await decodes(edge, shell, label),
              'shell hears': await hears(shell, label),
              'edge hears': await hears(edge, label),
            }
          : await bothWays(shell, edge, label);
        expect(documents.length === 0, `${label}: the page was loaded again`);
        expect(mediaSockets.length === 0, `${label}: a new media connection`);
        expect(
          lines(shell.shell, 'call.leave-told', at).length === 0,
          `${label}: the page was told to leave`,
        );
        expect((await seated()) === 'CALL_PARTICIPANT_STATE_JOINED', `${label}: the seat moved`);
        r[label] = {
          exit: code,
          link: second.link,
          personShowSuppressed: show.activate,
          callWindow: minimised ? 'minimised' : 'open',
          opened:
            lines(shell.shell, 'open.page', at).length +
              lines(shell.shell, 'open.navigate', at).length >
            0
              ? lines(shell.shell, 'open.page', at).length > 0
                ? 'page'
                : 'navigate'
              : 'none',
          media,
        };
      }
      expect(
        (r['second start with a link'] as { opened: string }).opened === 'page',
        'the link reached the page by a navigation, not by the page',
      );
      r.reload = await reloadDuringCall(rig, shell, edge, callId, conversationId);
      expectNothingShown(shell.shell);
      return r;
    });
  },

  /**
   * The shell's page process fails during a call (m5-shell-crash-reload, crashInCall): first a 1:1 call the shell made
   * (Edge answered, both cameras on), then a meeting by link both joined. Each time the shell loads the page again by
   * itself and the page does not join again (P55); the seat waits P48's 45 s from the media server's report and is
   * then found left: the 1:1 call ends as completed for both, the meeting goes on for Edge, who then leaves it.
   */
  async 'call-crash'(ctx) {
    const rig = need(ctx);
    return withPair(rig, 'call-crash', PEOPLE.crash, [], async (shell, edge, conversationId) => {
      const r: Record<string, unknown> = {};
      // 1. A 1:1 call.
      const callId = await shellCalls(rig, shell, edge, conversationId);
      await decodes(edge, shell, 'before the failure');
      const oneToOne = await crashInCall(
        rig,
        shell,
        edge,
        callId,
        () => callWindow(edge, shell).isVisible(),
        true,
      );
      r.oneToOne = oneToOne;
      if (await callWindow(edge, shell).isVisible()) {
        await callWindow(edge, shell)
          .getByRole('button', { name: edge.t.callKit('leave'), exact: true })
          .click();
        await callWindow(edge, shell).waitFor({ state: 'hidden', timeout: MEDIA_WAIT });
      }
      // 2. A meeting by link.
      const title = 'Kabuk çökme toplantısı';
      const meeting = await createMeeting(rig, shell.who.ordinal, title);
      await joinMeeting(shell, meeting.link, title);
      await joinMeeting(edge, meeting.link, title);
      const edgeMeeting = edge.page.getByRole('region', {
        name: edge.t.callRoom('windowLabel', { name: title }),
      });
      // A failure of its own: the first in the shell's minute (crash.rs), so it is loaded again at once.
      await sleep(Math.max(0, (oneToOne.crashAt as number) + 61_000 - Date.now()));
      r.meeting = await crashInCall(
        rig,
        shell,
        edge,
        meeting.id,
        () => edgeMeeting.isVisible(),
        false,
      );
      expect(
        await edgeMeeting.isVisible(),
        'Edge was put out of the meeting by the shell page process failing',
      );
      await edgeMeeting.getByRole('button', { name: edge.t.callKit('leave'), exact: true }).click();
      await edgeMeeting.waitFor({ state: 'hidden', timeout: MEDIA_WAIT });
      r.permissions = expectGranted(shell.shell, rig.nodeUrl);
      expectNothingShown(shell.shell);
      return r;
    });
  },
};

/** Scenarios of this file: they need the node with real media (main.ts starts it once for the run). */
export const CALL_NODE: ReadonlySet<string> = new Set(Object.keys(callScenarios));
