// The page's process fails inside the shell (docs/m5-plan.md P51 d; src-tauri/src/crash.rs; README, "Sayfa süreci
// çökerse"). No node: the media scenarios' two loopback origins (probe/servers.ts), A pinned. The shell runs hidden and
// muted with fake devices; nothing is shown on screen.
//
// The page's renderer is made to fail through DevTools' own `Page.crash` on the shell's page (Chrome DevTools Protocol,
// Page domain: "Crashes renderer on the IO thread"), sent over the test build's DevTools port to that one page target,
// so no process is chosen by the harness. The browser process is stopped by its pid, and only a process that is
// `msedgewebview2.exe`, a child of this scenario's own shell process, whose command line names this scenario's own
// profile folder as its user data folder and carries no `--type=` (the browser process; its renderers, GPU and utility
// processes carry one): never a browser of the person's, never another run's shell.
import { spawn } from 'node:child_process';
import { join, resolve } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { expect, Failure, waitUntil } from './lib.ts';
import type { Entry, Shell } from './lib.ts';
import { debugPort, fresh, withMediaShell, withPair } from './media.ts';
import type { Run } from './media.ts';
import { Observer } from './observer.ts';
import type { Origin } from './probe/servers.ts';

interface Ctx {
  readonly out: string;
  log(line: string): void;
}

type Scenario = (ctx: Ctx) => Promise<Record<string, unknown>>;

const LOCAL = 'http://tauri.localhost';
/** A call id (UUIDv7-shaped, as the server's). */
const CALL_ID = '0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a77';
const BOTH = '{ video: true, audio: true }';

const lines = (shell: Shell, kind: string, since = 0, where: (e: Entry) => boolean = () => true) =>
  shell.entries().filter((e) => e.kind === kind && e.t >= since && where(e));

interface Invoked {
  readonly ok: boolean;
  readonly value?: unknown;
  readonly error?: string;
}

const invokeOn = async (page: Observer, cmd: string, args: Record<string, unknown> = {}) =>
  (await page.eval(`probe.invoke(${JSON.stringify(cmd)}, ${JSON.stringify(args)})`)) as Invoked;

/** A command from one of the shell's own pages (they have no probe script). */
const invokeLocal = async (page: Observer, cmd: string, args: Record<string, unknown> = {}) =>
  (await page.eval(
    `window.__TAURI_INTERNALS__.invoke(${JSON.stringify(cmd)}, ${JSON.stringify(args)}).then((value) => ({ ok: true, value }), (e) => ({ ok: false, error: String(e) }))`,
  )) as Invoked;

async function probeNow(shell: Shell): Promise<Entry> {
  const at = Date.now();
  await shell.second(['--test-probe']);
  return shell.waitFor('probe', (e) => e.t >= at, 15_000);
}

/** Opens a connection to A's page and waits for its script and frames. */
async function pageOf(run: Run, a: Origin): Promise<Observer> {
  const page = await Observer.open(debugPort(run), a.origin);
  try {
    await waitUntil(
      'the page script',
      async () => (await page.eval('typeof window.probe')) === 'object',
    );
    await waitUntil(
      'the frames loaded',
      async () =>
        (await page.eval(`['same', 'nest'].every((id) => probe.frameReady(id) === true)`)) === true,
    );
    return page;
  } catch (error) {
    page.close();
    throw error;
  }
}

/** The renderer of the page fails: DevTools' `Page.crash` on that page (no answer comes: not awaited). */
function crash(page: Observer): void {
  void page.send('Page.crash').catch(() => undefined);
}

/** A page of A has loaded since `since` (the shell's own navigation or the page's). */
const loadedOnA = (shell: Shell, a: Origin, since: number, timeoutMs = 30_000) =>
  shell.waitFor(
    'nav.done',
    (e) => e.t >= since && e.origin === a.origin && e.completion === 'Loaded',
    timeoutMs,
  );

/**
 * What the first page got, the page that came back gets: the pin stays the run's one (no second grant, the ping
 * confirms the same origin), the bridge answers version 2, camera and microphone to the main frame without a question
 * and unsaved, refused to every frame in the frame's own event, a screen capture from the main frame goes on (held at
 * the event in a test build) and from a frame is cancelled.
 */
async function sameAsFirst(
  shell: Shell,
  page: Observer,
  a: Origin,
  since: number,
): Promise<Record<string, unknown>> {
  const grants = lines(shell, 'bridge.granted');
  expect(
    grants.length === 1 && grants[0]?.origin === a.origin,
    `the pin: ${JSON.stringify(grants)}`,
  );
  await shell.waitFor(
    'origin.confirm',
    (e) => e.t >= since && e.origin === a.origin && e.outcome === 'AlreadyPinned',
    20_000,
  );
  const hello = await invokeOn(page, 'desktop_hello');
  expect(
    hello.ok && (hello.value as { version?: number }).version === 2,
    `the bridge: ${JSON.stringify(hello)}`,
  );
  const at = Date.now();
  const main = (await page.eval(`probe.gum(${BOTH})`)) as Record<string, unknown>;
  expect(main.ok === true, `the main frame was refused the camera: ${JSON.stringify(main)}`);
  const granted = lines(
    shell,
    'permission',
    at,
    (e) => e.level === 'webview' && (e.device === 'camera' || e.device === 'microphone'),
  );
  expect(
    granted.length >= 2 &&
      granted.every((e) => e.answer === 'grant' && e.notSaved === true && e.origin === a.origin),
    `the main frame's camera and microphone: ${JSON.stringify(granted)}`,
  );
  const frames: Record<string, unknown> = {};
  for (const [name, expression] of [
    ['same-origin frame', `probe.inFrame('same', 'gum', [${BOTH}])`],
    ['other-origin frame', `probe.inFrame('other', 'gum', [${BOTH}])`],
  ] as const) {
    const from = Date.now();
    const got = (await page.eval(expression)) as Record<string, unknown>;
    await sleep(300);
    const frame = lines(shell, 'permission', from, (e) => e.level === 'frame');
    const leaked = lines(
      shell,
      'permission',
      from,
      (e) => e.level === 'webview' && (e.device === 'camera' || e.device === 'microphone'),
    );
    expect(got.ok !== true, `${name}: given ${JSON.stringify(got)}`);
    expect(
      frame.length > 0 && frame.every((e) => e.answer === 'deny') && leaked.length === 0,
      `${name}: not refused in the frame's own event: ${JSON.stringify({ frame, leaked })}`,
    );
    frames[name] = got.name;
  }
  const capture: Record<string, unknown> = {};
  for (const [name, expression, isMain] of [
    ['main frame', `probe.gdm({ video: true }, 1000)`, true],
    ['same-origin frame', `probe.inFrame('same', 'gdm', [{ video: true }, 1000])`, false],
  ] as const) {
    const from = Date.now();
    const got = (await page.eval(expression)) as Record<string, unknown>;
    await sleep(300);
    const events = lines(shell, 'capture.starting', from);
    const [e] = events;
    expect(
      got.ok !== true && e !== undefined && events.length === 1,
      `${name}: ${JSON.stringify({ got, events })}`,
    );
    expect(
      isMain
        ? e.mainFrame === true &&
            e.decision === 'proceed' &&
            e.held === true &&
            e.origin === a.origin
        : e.mainFrame === false && e.decision === 'cancel',
      `${name}: ${JSON.stringify(e)}`,
    );
    capture[name] = e.decision;
  }
  return { hello: (hello.value as { version: number }).version, frames, capture };
}

/**
 * Pids of the browser process of the WebView2 whose user data folder is `profile` and whose host is the shell process
 * `parent`: `msedgewebview2.exe`, started by `parent`, the folder in its command line as `--user-data-dir` (itself or
 * its `EBWebView`, then a quote, a space or the end, so a longer folder that starts the same never matches), and no
 * `--type=` switch. The answer is trusted only when PowerShell ended with code 0.
 */
async function browserProcesses(profile: string, parent: number): Promise<number[]> {
  const script =
    "$ErrorActionPreference = 'Stop'; Get-CimInstance Win32_Process -Filter \"Name='msedgewebview2.exe'\" | ForEach-Object { [string]$_.ProcessId + ' ' + [string]$_.ParentProcessId + ' ' + $_.CommandLine }";
  const { out, code } = await new Promise<{ out: string; code: number | null }>((ok) => {
    const ps = spawn('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', script], {
      windowsHide: true,
    });
    let text = '';
    ps.stdout.on('data', (d: Buffer) => (text += d.toString()));
    ps.on('close', (c) => {
      ok({ out: text, code: c });
    });
    ps.on('error', () => {
      ok({ out: '', code: null });
    });
  });
  if (code !== 0) throw new Failure(`the process query failed (exit ${String(code)})`);
  const folder = resolve(profile).toLowerCase();
  // WebView2 gives its browser the folder's `EBWebView` sub-folder.
  const mine = new RegExp(
    `--user-data-dir="?${folder.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}(\\\\ebwebview)?("|\\s|$)`,
  );
  return out
    .split(/\r?\n/)
    .map((l) => l.trim())
    .filter((l) => l !== '')
    .map((l) => {
      const [pid = '', ppid = ''] = l.split(' ', 2);
      return {
        pid: Number(pid),
        ppid: Number(ppid),
        line: l.slice(pid.length + ppid.length + 2).toLowerCase(),
      };
    })
    .filter((p) => Number.isInteger(p.pid) && p.pid > 0 && p.ppid === parent)
    .filter((p) => mine.test(p.line) && !p.line.includes('--type='))
    .map((p) => p.pid);
}

/** The pid of this scenario's shell's one browser process (`browserProcesses`); anything else fails the run. */
async function theBrowser(shell: Shell): Promise<number> {
  const host = shell.child.pid;
  if (host === undefined) throw new Failure('the shell process has no pid');
  const browsers = await browserProcesses(join(shell.data, 'WebView2'), host);
  const [pid] = browsers;
  if (browsers.length !== 1 || pid === undefined)
    throw new Failure(`the shell's browser process: ${JSON.stringify(browsers)}`);
  return pid;
}

export const crashScenarios: Record<string, Scenario> = {
  /**
   * The page's renderer fails: the shell loads the page again at once, and what the dead page said (a call, work in
   * hand) is forgotten; the page that came back gets exactly what the first got. A second failure within the minute
   * loads it again after three seconds, the third stops: the shell's own page in its "cannot show" form, nothing loaded
   * by itself (a failed browser process meanwhile builds the window again with that page, still crashed), until the
   * person's retry brings the application back. Then the browser process fails: the window is built
   * again and the page gets the same once more.
   */
  async 'crash-reload'(ctx) {
    return withPair(async (pair) =>
      withMediaShell('crash-reload', fresh(ctx, 'cr'), pair, [], async (run) => {
        const { shell } = run;
        const a = pair.a;
        const r: Record<string, unknown> = {};

        // The dead page's call and work in hand: held before, forgotten once its process is gone.
        expect((await invokeOn(run.page, 'desktop_hello')).ok, 'hello');
        expect((await invokeOn(run.page, 'desktop_set_pending', { pending: true })).ok, 'pending');
        expect(
          (await invokeOn(run.page, 'desktop_set_in_call', { callId: CALL_ID })).ok,
          'in call',
        );
        const before = await probeNow(shell);
        expect(
          before.pending === true && before.inCall === true,
          `before: ${JSON.stringify(before)}`,
        );

        // 1. The renderer fails: loaded again at once.
        const first = Date.now();
        crash(run.page);
        run.page.close();
        const failed = await shell.waitFor(
          'webview.process-failed',
          (e) => e.t >= first && e.page === 'renderer',
          15_000,
        );
        const recovery = await shell.waitFor('page.recovery', (e) => e.t >= first, 10_000);
        expect(
          recovery.decision === 'reload' && recovery.attempt === 1 && recovery.delayMs === 0,
          `the first failure: ${JSON.stringify(recovery)}`,
        );
        const loaded = await loadedOnA(shell, a, first);
        const after = await probeNow(shell);
        expect(
          after.pending === false && after.inCall === false,
          `the dead page's call and work in hand were kept: ${JSON.stringify(after)}`,
        );
        let page = await pageOf(run, a);
        r.renderer = {
          processKind: failed.processKind,
          reason: failed.reason,
          failedToLoadedMs: Math.round(loaded.t - failed.t),
          crashToLoadedMs: Math.round(loaded.t - first),
          checks: await sameAsFirst(shell, page, a, first),
        };

        // 2. A second failure within the minute: loaded again after the pause.
        const second = Date.now();
        crash(page);
        page.close();
        const recovery2 = await shell.waitFor(
          'page.recovery',
          (e) => e.t >= second && e.page === 'renderer',
          15_000,
        );
        expect(
          recovery2.decision === 'reload' && recovery2.attempt === 2 && recovery2.delayMs === 3000,
          `the second failure: ${JSON.stringify(recovery2)}`,
        );
        const reload2 = await shell.waitFor('page.reload', (e) => e.t >= second, 15_000);
        expect(
          reload2.t - recovery2.t >= 2900,
          `the second reload did not wait: ${String(reload2.t - recovery2.t)} ms`,
        );
        const loaded2 = await loadedOnA(shell, a, second);
        page = await pageOf(run, a);

        // 3. The third within the minute: the shell stops and shows its own page.
        const third = Date.now();
        crash(page);
        page.close();
        const gaveUp = await shell.waitFor('page.gave-up', (e) => e.t >= third, 15_000);
        expect(gaveUp.failures === 3, `gave up: ${JSON.stringify(gaveUp)}`);
        await shell.waitFor(
          'nav.done',
          (e) => e.t >= third && e.origin === LOCAL && e.completion === 'Loaded',
          15_000,
        );
        let local = await Observer.open(debugPort(run), LOCAL);
        let crashedState: Invoked;
        try {
          await sleep(500);
          crashedState = await invokeLocal(local, 'local_state');
          const title = (await local.eval(
            "document.getElementById('title').textContent",
          )) as string;
          expect(
            crashedState.ok && (crashedState.value as { crashed?: boolean }).crashed === true,
            `the shell's page is not in its crashed form: ${JSON.stringify(crashedState)}`,
          );
          expect(title !== '', 'the shell page shows no title');
          // Resting: nothing is loaded by itself.
          await sleep(8_000);
          const loads = lines(shell, 'nav.start', gaveUp.t, (e) => e.origin === a.origin);
          const reloads = lines(shell, 'page.reload', gaveUp.t);
          expect(
            loads.length === 0 && reloads.length === 0,
            `loaded by itself after giving up: ${JSON.stringify({ loads, reloads })}`,
          );
          r.loop = {
            secondReloadAfterMs: Math.round(reload2.t - recovery2.t),
            firstToThirdS: Math.round((third - first) / 100) / 10,
            secondLoadedMs: Math.round(loaded2.t - second),
            gaveUpMs: Math.round(gaveUp.t - third),
            title,
          };
          // Resting, the browser process fails: it closed the web view and the shell's page with it, so the window is
          // built again with that page, still in its crashed form (nothing of the application is loaded).
          local.close();
          const restingKill = Date.now();
          process.kill(await theBrowser(shell));
          const restingRecovery = await shell.waitFor(
            'page.recovery',
            (e) => e.t >= restingKill && e.page === 'browser',
            15_000,
          );
          expect(
            restingRecovery.decision === 'resting',
            `resting: ${JSON.stringify(restingRecovery)}`,
          );
          const restingRebuilt = await shell.waitFor(
            'webview.recreated',
            (e) => e.t >= restingKill,
            30_000,
          );
          await shell.waitFor(
            'nav.done',
            (e) => e.t >= restingKill && e.origin === LOCAL && e.completion === 'Loaded',
            15_000,
          );
          local = await Observer.open(debugPort(run), LOCAL);
          await sleep(500);
          const stillCrashed = await invokeLocal(local, 'local_state');
          expect(
            stillCrashed.ok && (stillCrashed.value as { crashed?: boolean }).crashed === true,
            `the page built again while resting is not in its crashed form: ${JSON.stringify(stillCrashed)}`,
          );
          expect(
            lines(shell, 'nav.start', restingKill, (e) => e.origin === a.origin).length === 0,
            'the application was loaded while resting',
          );
          (r.loop as Record<string, unknown>).restingRecreatedMs = restingRebuilt.ms;
          // The person's retry.
          const retryAt = Date.now();
          // Not awaited in the page: the retry replaces the page before its answer could come back.
          await local.eval(
            "void window.__TAURI_INTERNALS__.invoke('local_retry_now', {}).catch(() => undefined); true",
          );
          await shell.waitFor('page.retry', (e) => e.t >= retryAt, 10_000);
          const back = await loadedOnA(shell, a, retryAt);
          (r.loop as Record<string, unknown>).retryToLoadedMs = Math.round(back.t - retryAt);
        } finally {
          local.close();
        }
        page = await pageOf(run, a);
        page.close();

        // 4. The browser process fails: the window is built again.
        const fourth = Date.now();
        process.kill(await theBrowser(shell));
        const failedBrowser = await shell.waitFor(
          'webview.process-failed',
          (e) => e.t >= fourth && e.page === 'browser',
          15_000,
        );
        const rebuilt = await shell.waitFor('webview.recreated', (e) => e.t >= fourth, 30_000);
        const loaded4 = await loadedOnA(shell, a, fourth);
        page = await pageOf(run, a);
        try {
          const cleared = lines(shell, 'permission.saved', fourth);
          expect(
            cleared.length === 1,
            `the new web view did not clear the saved answers first: ${JSON.stringify(cleared)}`,
          );
          r.browser = {
            processKind: failedBrowser.processKind,
            recreatedMs: rebuilt.ms,
            killToLoadedMs: Math.round(loaded4.t - fourth),
            checks: await sameAsFirst(shell, page, a, fourth),
          };
          expect(
            lines(shell, 'window.shown').length === 0 &&
              lines(shell, 'window.show-refused').length === 0,
            'a window was shown',
          );
        } finally {
          page.close();
        }
        // withMediaShell closes its own (first) connection; it is closed already.
        return r;
      }),
    );
  },
};

/** Scenarios of this file: no node. */
export const CRASH_NO_NODE: ReadonlySet<string> = new Set(Object.keys(crashScenarios));
