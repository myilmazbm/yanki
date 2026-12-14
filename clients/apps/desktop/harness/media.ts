// Camera, microphone and the start of a screen capture in the shell (docs/m5-plan.md K6, T14 (a) and (b); README,
// "Kamera, mikrofon ve ekran paylaşımı"). No node: two loopback origins of the harness (probe/servers.ts), A pinned
// (its ping names itself) and B another. The shell runs hidden, muted, with Chromium's fake camera and microphone
// (never the fake media dialog: it bypasses the shell's handler) and never opens WebView2's picker: in a test build a
// capture the main frame may start is recorded and stopped at its event (`--test-capture-picker` is the CI probe's).
// What a request got is read from the page (the error's name) and from the shell's log (`permission`,
// `capture.starting`), never from a question on screen: a question WebView2 would show holds the request, in a hidden
// window, until the shell quits.
import { join } from 'node:path';
import { rmSync } from 'node:fs';
import { setTimeout as sleep } from 'node:timers/promises';
import { freePort } from '../../web/e2e/rig/server.ts';
import { expect, launchShell, outRoot, waitUntil } from './lib.ts';
import type { Entry, Shell } from './lib.ts';
import { Observer } from './observer.ts';
import { startPair } from './probe/servers.ts';
import type { Origin } from './probe/servers.ts';

interface Ctx {
  readonly out: string;
  log(line: string): void;
}

type Scenario = (ctx: Ctx) => Promise<Record<string, unknown>>;

/** The arguments of every media run: muted, fake devices only. */
export const FAKE_DEVICES = [
  '--test-browser-arg',
  '--mute-audio',
  '--test-browser-arg',
  '--use-fake-device-for-media-stream',
] as const;

const CAMERA = '{ video: true }';
const BOTH = '{ video: true, audio: true }';

interface Run {
  readonly shell: Shell;
  readonly page: Observer;
  /** The page's own call, awaited (`window.probe.<expression>`). */
  call(expression: string): Promise<Record<string, unknown>>;
  /** The shell's lines of `kind` written since `since`. */
  lines(kind: string, since: number, where?: (e: Entry) => boolean): Entry[];
}

/** Starts a hidden shell on A (data folder `data`), waits for the pin and the page's script, runs `body`, quits. */
async function withMediaShell<T>(
  name: string,
  data: string,
  pair: { a: Origin },
  extra: readonly string[],
  body: (run: Run) => Promise<T>,
): Promise<T> {
  const port = await freePort();
  const shell = await launchShell({
    name,
    data,
    args: [
      '--test-installed-url',
      `${pair.a.origin}/`,
      '--test-debug-port',
      String(port),
      ...FAKE_DEVICES,
      ...extra,
    ],
  });
  let page: Observer | undefined;
  try {
    await shell.waitFor('bridge.granted', () => true, 60_000);
    page = await Observer.open(port, pair.a.origin);
    const p = page;
    await waitUntil(
      'the page script',
      async () => (await p.eval('typeof window.probe')) === 'object',
    );
    await waitUntil(
      'the frames loaded',
      async () =>
        (await p.eval(`['same', 'nest'].every((id) => probe.frameReady(id) === true)`)) === true,
    );
    const run: Run = {
      shell,
      page: p,
      call: async (expression) => (await p.eval(`probe.${expression}`)) as Record<string, unknown>,
      lines: (kind, since, where = () => true) =>
        shell.entries().filter((e) => e.kind === kind && e.t >= since && where(e)),
    };
    return await body(run);
  } finally {
    page?.close();
    await shell.quit();
  }
}

async function withPair<T>(body: (pair: { a: Origin; b: Origin }) => Promise<T>): Promise<T> {
  const pair = await startPair();
  try {
    return await body(pair);
  } finally {
    await pair.a.close();
    await pair.b.close();
  }
}

/**
 * A fresh data folder directly under the run's output folder, with a short name: a WebView2 profile's deepest files reach
 * the 260-character path limit otherwise.
 */
function fresh(_ctx: Ctx, name: string): string {
  const data = join(outRoot(), name);
  rmSync(data, { recursive: true, force: true });
  return data;
}

/** The camera (and microphone) lines of the web view's handler for origin A since `since`. */
const webviewMedia = (run: Run, since: number, origin: string) =>
  run.lines(
    'permission',
    since,
    (e) =>
      e.level === 'webview' &&
      (e.device === 'camera' || e.device === 'microphone') &&
      e.origin === origin,
  );

/** The `permission.saved` line of this start: how many camera and microphone answers the profile held. */
const savedAtStart = (run: Run) => run.lines('permission.saved', 0)[0]?.media;

export const mediaScenarios: Record<string, Scenario> = {
  /**
   * K6: the pinned origin's main frame gets camera and microphone without a question and nothing is saved; a second
   * start with the policy off on the same profile is asked again (the handler's record says "ask": no saved answer
   * kept the event away) and leaves it to WebView2's own question.
   */
  async 'media-grant'(ctx) {
    return withPair(async (pair) => {
      const data = fresh(ctx, 'mg');
      const first = await withMediaShell('media-grant-1', data, pair, [], async (run) => {
        const since = Date.now();
        const got = await run.call(`gum(${BOTH})`);
        expect(got.ok === true, `the main frame was refused: ${JSON.stringify(got)}`);
        const lines = webviewMedia(run, since, pair.a.origin);
        const kinds = new Set(lines.map((e) => e.device));
        expect(
          kinds.has('camera') &&
            kinds.has('microphone') &&
            lines.every((e) => e.answer === 'grant' && e.notSaved === true),
          `not granted without a question, unsaved: ${JSON.stringify(lines)}`,
        );
        return {
          tracks: got.tracks,
          lines: lines.map((e) => ({ device: e.device, answer: e.answer })),
        };
      });
      const second = await withMediaShell(
        'media-grant-2',
        data,
        pair,
        ['--test-media-policy', '0'],
        async (run) => {
          expect(
            savedAtStart(run) === 0,
            `the first start left an answer: ${String(savedAtStart(run))}`,
          );
          const policy = run.lines('policy.media', 0)[0];
          expect(policy?.autoGrant === false, `policy not read as off: ${JSON.stringify(policy)}`);
          const since = Date.now();
          await run.call(`gumLater(${CAMERA})`);
          await run.shell.waitFor(
            'permission',
            (e) => e.t >= since && e.device === 'camera' && e.level === 'webview',
            15_000,
          );
          const lines = webviewMedia(run, since, pair.a.origin);
          expect(
            lines.length > 0 && lines.every((e) => e.answer === 'ask' && e.notSaved === true),
            `with the policy off the handler did not leave it to the question: ${JSON.stringify(lines)}`,
          );
          await sleep(1000);
          const pending = (await run.page.eval('probe.pending')) as Record<string, unknown>;
          expect(
            pending.state === 'waiting',
            `with the policy off the camera was given without the question: ${JSON.stringify(pending)}`,
          );
          return { lines: lines.map((e) => ({ device: e.device, answer: e.answer })), pending };
        },
      );
      return { first, second };
    });
  },

  /**
   * An answer an older build saved ("allow" for camera and microphone) is cleared at the start, before the first
   * navigation: with it the event never comes and the page has the camera whatever the shell's rule; once cleared, the
   * handler is asked again (here with the policy off: it leaves it to the question).
   */
  async 'media-saved'(ctx) {
    return withPair(async (pair) => {
      const data = fresh(ctx, 'ms');
      const older = await withMediaShell(
        'media-saved-1',
        data,
        pair,
        ['--test-media-saved-allow'],
        async (run) => {
          const saved = run.lines('test.media-saved', 0);
          expect(
            saved.length === 2 && saved.every((e) => e.ok === true),
            `the older build's answer was not saved: ${JSON.stringify(saved)}`,
          );
          const since = Date.now();
          const got = await run.call(`gum(${BOTH})`);
          const lines = webviewMedia(run, since, pair.a.origin);
          return { got: got.ok === true ? 'given' : got.name, handlerLines: lines.length };
        },
      );
      expect(
        older.got === 'given' && older.handlerLines === 0,
        `with a saved answer the camera should be given without the handler (the bypass the clearing closes): ${JSON.stringify(older)}`,
      );
      const now = await withMediaShell(
        'media-saved-2',
        data,
        pair,
        ['--test-media-policy', '0'],
        async (run) => {
          const cleared = run.lines('permission.cleared', 0);
          expect(
            savedAtStart(run) === 2 && cleared.length === 2 && cleared.every((e) => e.ok === true),
            `the saved answers were not cleared: ${JSON.stringify({ saved: savedAtStart(run), cleared })}`,
          );
          const firstNav = run.lines('nav.start', 0, (e) => e.origin === pair.a.origin)[0];
          const lastClear = Math.max(...cleared.map((e) => e.t));
          expect(
            firstNav !== undefined && lastClear <= firstNav.t,
            `cleared after the first navigation started: ${String(lastClear)} > ${String(firstNav?.t)}`,
          );
          const since = Date.now();
          await run.call(`gumLater(${CAMERA})`);
          await run.shell.waitFor(
            'permission',
            (e) => e.t >= since && e.device === 'camera' && e.level === 'webview',
            15_000,
          );
          const lines = webviewMedia(run, since, pair.a.origin);
          expect(
            lines.every((e) => e.answer === 'ask'),
            `the policy is off: ${JSON.stringify(lines)}`,
          );
          return {
            cleared: cleared.length,
            clearedBeforeNavigationMs: Math.round(firstNav.t - lastClear),
            lines: lines.map((e) => ({ device: e.device, answer: e.answer })),
          };
        },
      );
      return { older, now };
    });
  },

  /**
   * Every frame-level request for camera and microphone is refused in the frame's own event, whatever its origin: a
   * frame of another origin, a frame of another origin inside a same-origin frame, a same-origin frame. The web view's
   * handler never sees them (it would see the page's origin). A page of another origin the window was redirected to (an
   * identity provider's) is refused by origin.
   */
  async 'media-frames'(ctx) {
    return withPair(async (pair) => {
      return withMediaShell('media-frames', fresh(ctx, 'mf'), pair, [], async (run) => {
        const results: Record<string, unknown> = {};
        for (const [name, expression] of [
          ['same-origin frame', `inFrame('same', 'gum', [${BOTH}])`],
          ['other-origin frame', `inFrame('other', 'gum', [${BOTH}])`],
          [
            'other-origin frame in a same-origin frame',
            `inFrame('nest', 'inFrame', ['inner', 'gum', [${BOTH}]])`,
          ],
        ] as const) {
          const since = Date.now();
          const got = await run.call(expression);
          await sleep(300);
          const frame = run.lines('permission', since, (e) => e.level === 'frame');
          const leaked = run.lines(
            'permission',
            since,
            (e) => e.level === 'webview' && (e.device === 'camera' || e.device === 'microphone'),
          );
          expect(got.ok !== true, `${name}: given ${JSON.stringify(got)}`);
          expect(
            frame.length > 0 && frame.every((e) => e.answer === 'deny' && e.notSaved === true),
            `${name}: not refused in the frame's own event: ${JSON.stringify(frame)}`,
          );
          expect(
            leaked.length === 0,
            `${name}: reached the web view's handler: ${JSON.stringify(leaked)}`,
          );
          results[name] = { error: got.name, frameLines: frame.length };
        }
        // The identity provider's page: the window goes to B through a redirect of A.
        const since = Date.now();
        await run.page.eval(
          `location.href = '/redirect/' + encodeURIComponent(${JSON.stringify(`${pair.b.origin}/frame.html`)})`,
        );
        await run.shell.waitFor(
          'nav.done',
          (e) => e.t >= since && e.origin === pair.b.origin && e.completion === 'Loaded',
          30_000,
        );
        const other = await Observer.open(debugPort(run), pair.b.origin);
        try {
          await waitUntil(
            'B page script',
            async () => (await other.eval('typeof window.probe')) === 'object',
          );
          const got = (await other.eval(`probe.gum(${CAMERA})`)) as Record<string, unknown>;
          await sleep(300);
          const lines = run.lines('permission', since, (e) => e.device === 'camera');
          expect(
            got.ok !== true,
            `the other origin's page was given the camera: ${JSON.stringify(got)}`,
          );
          expect(
            lines.length > 0 &&
              lines.every(
                (e) => e.answer === 'deny' && e.reason === 'origin' && e.origin === pair.b.origin,
              ),
            `the other origin's page was not refused by origin: ${JSON.stringify(lines)}`,
          );
          results['page of another origin'] = { error: got.name };
        } finally {
          other.close();
        }
        return results;
      });
    });
  },

  /**
   * The start of a screen capture: from a same-origin frame and from a frame of another origin it is cancelled at the
   * event (the page sees NotAllowedError, no picker); from the pinned main frame it would go on to WebView2's picker,
   * which a test build stops at the event (`held`). Also the CI probe's ring, recorded: raised and withdrawn by a second
   * launch.
   */
  async 'media-capture'(ctx) {
    return withPair(async (pair) => {
      return withMediaShell('media-capture', fresh(ctx, 'mc'), pair, [], async (run) => {
        const results: Record<string, unknown> = {};
        for (const [name, expression, main] of [
          ['main frame', `gdm({ video: true }, 1000)`, true],
          ['same-origin frame', `inFrame('same', 'gdm', [{ video: true }, 1000])`, false],
          ['other-origin frame', `inFrame('other', 'gdm', [{ video: true }, 1000])`, false],
        ] as const) {
          const since = Date.now();
          const got = await run.call(expression);
          await sleep(300);
          const events = run.lines('capture.starting', since);
          expect(got.ok !== true, `${name}: a capture started: ${JSON.stringify(got)}`);
          const [e] = events;
          expect(
            e !== undefined && events.length === 1,
            `${name}: ${String(events.length)} capture events`,
          );
          if (main)
            expect(
              e.mainFrame === true &&
                e.decision === 'proceed' &&
                e.held === true &&
                e.origin === pair.a.origin,
              `${name}: ${JSON.stringify(e)}`,
            );
          else
            expect(
              e.mainFrame === false && e.decision === 'cancel' && e.reason === 'frame',
              `${name}: ${JSON.stringify(e)}`,
            );
          results[name] = { error: got.name, decision: e.decision, held: e.held, reason: e.reason };
        }
        const id = '0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b';
        const at = Date.now();
        await run.shell.second(['--test-ring', id]);
        const ring = await run.shell.waitFor('seam.ring', (e) => e.t >= at && e.tag === id, 15_000);
        await run.shell.second(['--test-ring-end', id]);
        await run.shell.waitFor('seam.ring-withdraw', (e) => e.t >= at && e.tag === id, 15_000);
        await run.shell.second(['--test-ring', 'a&action=answer']);
        await run.shell.waitFor('ring.refused', (e) => e.t >= at, 15_000);
        results.ring = {
          recorded: typeof ring.xml === 'string' && ring.xml.includes('incomingCall'),
        };
        return results;
      });
    });
  },
};

/** The DevTools port a media run's shell was given (from its command line, as the harness passed it). */
function debugPort(run: Run): number {
  const args = run.shell.child.spawnargs;
  const i = args.indexOf('--test-debug-port');
  return Number(args[i + 1]);
}

/** Scenarios of this file: no node. */
export const MEDIA_NO_NODE: ReadonlySet<string> = new Set(Object.keys(mediaScenarios));
