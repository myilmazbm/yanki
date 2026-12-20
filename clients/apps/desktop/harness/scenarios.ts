// The scenarios against the built shell and a real node (README, "Scenarios"). Each returns what it observed and
// throws a Failure when an expectation does not hold.
import { createHash, randomBytes } from 'node:crypto';
import {
  cpSync,
  existsSync,
  mkdirSync,
  readFileSync,
  readdirSync,
  rmSync,
  writeFileSync,
} from 'node:fs';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { spawn } from 'node:child_process';
import type { BrowserContext } from 'playwright-core';
import { freePort } from '../../web/e2e/rig/server.ts';
import {
  attach,
  dir,
  expect,
  Failure,
  invoke,
  median,
  OWN_DESKTOP,
  updaterRelaunch,
  waitUntil,
  withShell,
} from './lib.ts';
import type { Entry, Shell } from './lib.ts';
import { conversationsOf, SESSION_COOKIE, SESSION_HOURS } from './rig.ts';
import type { Rig } from './rig.ts';
import { startForwardProxy, startSide } from './servers.ts';
import { updateReal, updateRound } from './update.ts';
import { cutDesktop, cutWeb } from './cut.ts';
import { measureBudgets, signedInTemplate } from './budgets.ts';
import { flows } from './flows.ts';
import { presenceFlows, processName } from './presence.ts';
import { fallbackScenario, nowebviewScenario } from './fallback.ts';
import { quitScenario } from './quit.ts';
import { MEDIA_NO_NODE, mediaScenarios } from './media.ts';
import { RING_NO_NODE, ringScenarios } from './ring.ts';
import { CALL_NODE as REAL_CALL_NODE, callScenarios } from './call.ts';
import { MEASURE_NODE, MEASURE_NO_SHELL, measureScenarios } from './measure-calls/index.ts';
import { CRASH_NO_NODE, crashScenarios } from './crash.ts';
import type { CallRig } from './callrig.ts';

export interface Context {
  readonly rig: Rig;
  /** The node with real media (callrig.ts), in a run that names a call scenario (call.ts) and can start it. */
  readonly call?: CallRig | null;
  readonly out: string;
  log(line: string): void;
}

type Scenario = (ctx: Context) => Promise<Record<string, unknown>>;

const LOCAL = 'http://tauri.localhost';
const sha256 = (bytes: Buffer) => createHash('sha256').update(bytes).digest('hex');

async function signIn(context: BrowserContext, rig: Rig, ordinal: number): Promise<void> {
  await context.addCookies([
    {
      name: SESSION_COOKIE,
      value: rig.token(ordinal),
      domain: '127.0.0.1',
      path: '/',
      httpOnly: true,
      secure: true,
      sameSite: 'Lax',
      expires: Math.floor(Date.now() / 1000) + (SESSION_HOURS - 1) * 3600,
    },
  ]);
}

const kinds = (shell: Shell, kind: string) => shell.entries().filter((e) => e.kind === kind);
const granted = (shell: Shell) => kinds(shell, 'bridge.granted');

/** The shell's args for a run against `address` (the installation's value), with a DevTools port. */
function args(address: string, port: number, extra: readonly string[] = []): string[] {
  return ['--test-installed-url', address, '--test-debug-port', String(port), ...extra];
}

async function freshData(ctx: Context, name: string): Promise<string> {
  const data = join(ctx.out, name);
  rmSync(data, { recursive: true, force: true });
  mkdirSync(data, { recursive: true });
  return Promise.resolve(data);
}

/**
 * `DESKTOP_REAL_FOCUS=1`: a desktop of our own (the CI runner). Nothing has given it input, so the foreground lock
 * time-out has expired and Windows grants every request for the foreground (SetForegroundWindow, "Remarks"), as it
 * does on a person's desktop after a few minutes without keyboard or mouse; with nothing in front, any window shown
 * would take it. `basics` therefore puts another program in front first, as a person's own window would be, and judges
 * "shown without taking the foreground" against it. Without the switch (this machine: a person's windows are in front,
 * and ours must never take the focus here) nothing is started and the scenario runs as it always did.
 */
const REAL_FOCUS = process.env.DESKTOP_REAL_FOCUS === '1';

/** Another program the harness put in front of the desktop, seen there by the shell's own probe. */
interface Stage {
  /** The process the probe saw holding the foreground. */
  readonly pid: number;
  running(): boolean;
  /** Ends the program; safe to call more than once. */
  end(): void;
  describe(): string;
}

const isNotepad = (pid: number) => /^notepad\.exe$/i.test(processName(pid) ?? '');

/** Who holds the foreground by a probe of the shell, in words. */
function foregroundOf(probe: Entry): string {
  const pid = typeof probe.foregroundPid === 'number' ? probe.foregroundPid : 0;
  if (pid === 0) return 'no window';
  const shell = probe.foreground === true ? ', the shell itself' : '';
  return `pid ${String(pid)} (${processName(pid) ?? 'name unknown'}${shell})`;
}

async function probeNow(shell: Shell): Promise<Entry> {
  const at = Date.now();
  await shell.second(['--test-probe']);
  return shell.waitFor('probe', (e) => e.t >= at, 15_000);
}

/**
 * Starts notepad.exe (as the `focus` flow in presence.ts does) and waits until the probe of `shell`, a running hidden
 * shell, says that Notepad holds the foreground and the shell does not. The program is ended when this fails.
 */
async function otherProgramInFront(shell: Shell): Promise<Stage> {
  const other = spawn('notepad.exe', [], { stdio: 'ignore' });
  let spawnError: Error | undefined;
  other.on('error', (e) => {
    spawnError = e;
  });
  const started = other.pid ?? 0;
  let front = 0;
  const end = () => {
    other.kill();
    // notepad.exe may hand its window to another Notepad process: the one seen in front is ended too, if it still is one.
    if (front !== 0 && front !== started && isNotepad(front)) {
      try {
        process.kill(front);
      } catch {
        // Already gone.
      }
    }
  };
  const deadline = Date.now() + 15_000;
  try {
    for (;;) {
      if (spawnError !== undefined)
        throw new Failure(
          `the harness could not start another program to put in front (notepad.exe: ${spawnError.message}); the shell's window was not judged`,
        );
      let probe: Entry;
      try {
        probe = await probeNow(shell);
      } catch (e) {
        throw new Failure(
          `the harness could not put another program in front (the shell's probe did not answer: ${e instanceof Error ? e.message : String(e)}); the shell's window was not judged`,
        );
      }
      const pid = typeof probe.foregroundPid === 'number' ? probe.foregroundPid : 0;
      if (probe.foreground !== true && pid !== 0 && (pid === started || isNotepad(pid))) {
        front = pid;
        break;
      }
      if (Date.now() > deadline)
        throw new Failure(
          `the harness could not put another program in front: 15 s after notepad.exe started (pid ${String(started)}) the shell's probe says the foreground belongs to ${foregroundOf(probe)}; the shell's window was not judged`,
        );
      await sleep(500);
    }
  } catch (e) {
    end();
    throw e;
  }
  return {
    pid: front,
    running: () =>
      front === started ? other.exitCode === null && other.signalCode === null : isNotepad(front),
    end,
    describe: () => `notepad.exe, pid ${String(front)}`,
  };
}

/**
 * The shell's `focus.trace` lines (test build, `ui::trace_focus`): who held the foreground before the window was
 * shown, after it, a second later, when the WebView was created and when the first page had loaded, in the order
 * they were written. A failure of the judgement below carries them, so that it names the step at which the foreground
 * moved.
 */
function focusTrace(shell: Shell): string {
  const lines = shell.entries().filter((e) => e.kind === 'focus.trace');
  if (lines.length === 0) return 'focus trace: none (a test build without ui::trace_focus)';
  return `focus trace: ${lines
    .map(
      (e) =>
        `${String(e.step)}: foreground ${foregroundOf(e)}, threadActive ${String(e.threadActive)}, visible ${String(e.visible)}`,
    )
    .join('; ')}`;
}

/**
 * The relaunched window is judged. Without a stage exactly as before the switch existed; with one, the program put in
 * front must still hold the foreground at the judgement, so that a failure says whose it is. Every failure carries
 * the shell's focus trace.
 */
function judgeShown(probe: Entry, stage: Stage | undefined, shell: Shell): void {
  const trace = () => ` | ${focusTrace(shell)}`;
  if (stage === undefined) {
    expect(
      probe.visible === true && probe.foreground === false,
      `focus taken: ${JSON.stringify(probe)}${trace()}`,
    );
    return;
  }
  if (probe.foreground === true) {
    expect(
      stage.running(),
      `the program the harness put in front (${stage.describe()}) ended before the judgement: the harness lost its stage, the shell's window was not judged: ${JSON.stringify(probe)}${trace()}`,
    );
    throw new Failure(
      `focus taken from another program in front (${stage.describe()}): ${JSON.stringify(probe)}${trace()}`,
    );
  }
  expect(probe.visible === true, `not shown: ${JSON.stringify(probe)}${trace()}`);
  expect(
    probe.foregroundPid === stage.pid,
    `the harness lost its stage: at the judgement the foreground belongs to ${foregroundOf(probe)}, not to the program it put in front (${stage.describe()}); the shell did not take it${trace()}`,
  );
}

/** The start was the updater's relaunch with the window shown (not in the tray), as `updaterRelaunch` set it up. */
function relaunchedByUpdater(shell: Shell): void {
  const start = shell.entries().find((e) => e.kind === 'update.start');
  expect(
    start?.afterUpdate === true && start.background === false,
    `not the updater's relaunch with the window shown: ${JSON.stringify(start)}`,
  );
}

/**
 * Scenarios that need no node (main.ts starts none for a run that names only these): the media scenarios (media.ts) and
 * the call's (ring.ts); the real call's (call.ts) start the node with real media instead (main.ts, callrig.ts).
 */
export const NO_NODE: ReadonlySet<string> = new Set([
  ...MEDIA_NO_NODE,
  ...RING_NO_NODE,
  ...CRASH_NO_NODE,
  ...REAL_CALL_NODE,
  ...MEASURE_NODE,
]);

/** Scenarios that get the node with real media (callrig.ts): the real call's and the call measurements'. */
export const CALL_NODE: ReadonlySet<string> = new Set([...REAL_CALL_NODE, ...MEASURE_NODE]);

/** Scenarios that start no test build of the shell (main.ts does not ask for it). */
export const NO_SHELL: ReadonlySet<string> = new Set([
  'updatereal',
  'cut-web',
  ...MEASURE_NO_SHELL,
]);

/**
 * Scenarios that need files to end clean: a run naming one of them gets the test node (rig.ts) for all its scenarios.
 * `setup`, `earlylink` and `samename` live in flows.ts but need no file of the node: they stay on the product node.
 */
export const TEST_NODE: ReadonlySet<string> = new Set([
  'cut-desktop',
  'cut-web',
  'session',
  'message',
  'files',
  'reconnect',
  'leaving',
  'updatewait',
]);

export const scenarios: Record<string, Scenario> = {
  /** The product's flows inside the shell (flows.ts) and the shell's scenarios that came with them. */
  ...flows,
  /** Whether the person sees the window, and leaving in order (presence.ts). */
  ...presenceFlows,
  /** The cut flow (cut.ts, exit line 2): the desktop leg and the web leg. */
  'cut-desktop': cutDesktop,
  'cut-web': cutWeb,
  /** The update round (update.ts): the positive case to the hand-over, the second path, the refusals. */
  update: updateRound,
  /** The real installation and update, on a CI runner only (update.ts). */
  updatereal: updateReal,
  /** The fall-back from the system proxy resolver switch (fallback.ts). */
  fallback: fallbackScenario,
  /** A web view that cannot be created, and a hand-over to a first instance that answers nothing (fallback.ts). */
  nowebview: nowebviewScenario,
  /** `--quit` with nothing running, to a running shell, and together with a first start (quit.ts). */
  quit: quitScenario,
  /** Camera, microphone and the start of a screen capture, without a node (media.ts). */
  ...mediaScenarios,
  /** The ring of an incoming call, the tray's question during a call, the update held by a call (ring.ts). */
  ...ringScenarios,
  /** The shell as one side of a real call, against the node with real media (call.ts). */
  ...callScenarios,
  /** The call measurements (measure-calls/: exit lines 2, 3, 5 and 6 of M5). */
  ...measureScenarios,
  /** The page's process fails: reloaded, the loop guard, the window built again (crash.ts). */
  ...crashScenarios,
  /** The pin happens only after the shell's own confirmation; until then every command is refused. */
  async pin(ctx) {
    const { rig } = ctx;
    rig.front.pingMode = 'delay';
    rig.front.pingDelayMs = 4000;
    const port = await freePort();
    try {
      return await withShell(
        {
          name: 'pin',
          data: await freshData(ctx, 'pin'),
          args: args(`${rig.front.origin}/`, port),
        },
        async (shell) => {
          const loaded = await shell.waitFor(
            'nav.done',
            (e) => e.completion === 'Loaded' && e.origin === rig.front.origin,
          );
          const { browser, page } = await attach(port, rig.front.origin);
          const early = await invoke(page, 'desktop_hello');
          expect(!early.ok, 'a command answered before the confirmation');
          expect(granted(shell).length === 0, 'the bridge was granted before the confirmation');
          const grant = await shell.waitFor('bridge.granted', () => true, 20_000);
          const confirm = kinds(shell, 'origin.confirm').find((e) =>
            String(e.outcome).startsWith('Pinned'),
          );
          expect(
            confirm !== undefined && confirm.t <= grant.t,
            'granted without a Pinned confirmation',
          );
          expect(grant.t - loaded.t >= 3500, 'granted before the delayed ping answered');
          const later = await invoke(page, 'desktop_hello');
          expect(
            later.ok && (later.value as { version?: number }).version === 2,
            `hello after the pin: ${String(later.error)}`,
          );
          const shellPings = rig.front.pings.filter((p) => p.at >= shell.spawnedAt && !p.cookie);
          await browser.close();
          return {
            loadedToGrantMs: Math.round(grant.t - loaded.t),
            earlyError: early.error,
            grantedOrigin: grant.origin,
            pingsWithoutCookie: shellPings.length,
          };
        },
      );
    } finally {
      rig.front.pingMode = 'pass';
    }
  },

  /** An error page before the node is up does not pin; the shell shows its page, retries and recovers. */
  async errorpage(ctx) {
    const { rig } = ctx;
    const port = await freePort();
    await rig.front.down();
    let upAt = 0;
    try {
      return await withShell(
        {
          name: 'errorpage',
          data: await freshData(ctx, 'errorpage'),
          args: args(`${rig.front.origin}/`, port),
        },
        async (shell) => {
          const failed = await shell.waitFor('nav.done', (e) => e.completion === 'Failed', 30_000);
          await shell.waitFor('page.content', (e) => e.origin === LOCAL, 30_000);
          const { browser, page } = await attach(port, LOCAL);
          const onLocal = await invoke(page, 'desktop_hello');
          expect(!onLocal.ok, 'a bridge command answered on the local page');
          const state = await invoke(page, 'local_state');
          expect(state.ok, 'the local page cannot read its state');
          await sleep(3000);
          expect(granted(shell).length === 0, 'the bridge was granted while the node was down');
          const failedProbes = kinds(shell, 'unreachable.probe').filter(
            (e) => e.reachable === false,
          ).length;
          await browser.close();
          await rig.front.up();
          upAt = Date.now();
          const grant = await shell.waitFor('bridge.granted', () => true, 60_000);
          expect(grant.origin === rig.front.origin, 'pinned another origin');
          return {
            firstFailure: { status: failed.status, webError: failed.webError },
            failedProbesWhileDown: failedProbes,
            recoveredMsAfterUp: Math.round(grant.t - upAt),
            localState: state.value,
          };
        },
      );
    } finally {
      await rig.front.up();
    }
  },

  /** Pages of other origins (a captive portal, an identity provider reached by redirect) never get the bridge. */
  async redirects(ctx) {
    const { rig } = ctx;
    const side = await startSide();
    const third = await startSide();
    const result: Record<string, unknown> = {};
    try {
      // A portal answering 200 at the configured origin itself: its "ping" is a page, not the node's answer.
      rig.front.portal = true;
      const p1 = await freePort();
      result.portal = await withShell(
        {
          name: 'portal',
          data: await freshData(ctx, 'portal'),
          args: args(`${rig.front.origin}/`, p1),
        },
        async (shell) => {
          const confirm = await shell.waitFor('origin.confirm');
          const { browser, page } = await attach(p1, rig.front.origin);
          const r = await invoke(page, 'desktop_hello');
          expect(!r.ok, 'the portal page got the bridge');
          await sleep(1500);
          expect(granted(shell).length === 0, 'granted on the portal');
          await browser.close();
          return { confirm: confirm.outcome };
        },
      );
      rig.front.portal = false;

      // The node's first answer sends the window to an identity provider, whose form sends it back.
      rig.front.idpFirst = side.origin;
      const p2 = await freePort();
      result.idp = await withShell(
        { name: 'idp', data: await freshData(ctx, 'idp'), args: args(`${rig.front.origin}/`, p2) },
        async (shell) => {
          const atIdp = await shell.waitFor('origin.confirm', (e) => e.origin === side.origin);
          const { browser, context } = await attach(p2, side.origin);
          const idpPage = context.pages().find((pg) => pg.url().startsWith(side.origin));
          expect(idpPage !== undefined, 'no identity provider page');
          const onIdp = await invoke(idpPage, 'desktop_hello');
          expect(!onIdp.ok, 'the identity provider page got the bridge');
          expect(granted(shell).length === 0, 'granted at the identity provider');
          await idpPage.click('#go');
          const grant = await shell.waitFor('bridge.granted');
          expect(grant.origin === rig.front.origin, `pinned ${String(grant.origin)}`);
          await idpPage.waitForURL((u) => u.origin === rig.front.origin);
          const onNode = await invoke(idpPage, 'desktop_hello');
          expect(onNode.ok, 'no bridge on the node after the identity provider');
          // After the pin: back to the identity provider (an origin this run reached) - commands refused there.
          await idpPage.evaluate(
            (u) => {
              location.href = u;
            },
            `${side.origin}/authorize?return=${encodeURIComponent(`${rig.front.origin}/`)}`,
          );
          await idpPage.waitForURL((u) => u.origin === side.origin);
          const again = await invoke(idpPage, 'desktop_hello');
          expect(!again.ok, 'a command answered at the identity provider after the pin');
          await idpPage.click('#go');
          await idpPage.waitForURL((u) => u.origin === rig.front.origin);
          await idpPage.waitForLoadState('load');
          // An origin no redirect led to, and the shell's own page: refused before any request.
          const thirdHits = third.hits.length;
          await idpPage.evaluate((u) => {
            location.href = u;
          }, `${third.origin}/portal`);
          await shell.waitFor('nav.start', (e) => e.decision === 'DenyOrigin');
          await idpPage.evaluate(() => {
            location.href = 'http://tauri.localhost/setup.html';
          });
          await shell.waitFor('nav.start', (e) => e.decision === 'DenyAddress');
          await sleep(500);
          // The document of a refused origin never loads. (WebView2 158 may already have sent the request of a
          // page-initiated navigation it then cancels: observed, recorded below.)
          expect(
            !kinds(shell, 'page.content').some((e) => e.origin === third.origin),
            'a refused origin loaded',
          );
          expect(new URL(idpPage.url()).origin === rig.front.origin, 'the window left the node');
          const still = await invoke(idpPage, 'desktop_hello');
          expect(still.ok, 'the bridge was lost on the node');
          await browser.close();
          return {
            idpConfirm: atIdp.outcome,
            idpError: onIdp.error,
            grantedOrigin: grant.origin,
            grants: granted(shell).length,
            refusedOriginRequestsSeen: third.hits.length - thirdHits,
          };
        },
      );
      return result;
    } finally {
      rig.front.portal = false;
      rig.front.idpFirst = null;
      await side.close();
      await third.close();
    }
  },

  /** Another spelling of the address ends at the public origin, and the bridge is granted there. */
  async spelling(ctx) {
    const { rig } = ctx;
    const port = await freePort();
    const given = rig.front.origin.replace('127.0.0.1', 'localhost') + '/';
    return withShell(
      { name: 'spelling', data: await freshData(ctx, 'spelling'), args: args(given, port) },
      async (shell) => {
        const grant = await shell.waitFor('bridge.granted');
        expect(grant.origin === rig.front.origin, `pinned ${String(grant.origin)}`);
        const redirect = kinds(shell, 'nav.start').find((e) => e.redirected === true);
        return { given, pinned: grant.origin, redirected: redirect !== undefined };
      },
    );
  },

  /** A node whose publicOrigin is absent or names another origin gets no bridge. */
  async publicorigin(ctx) {
    const { rig } = ctx;
    const out: Record<string, unknown> = {};
    try {
      for (const mode of ['absent', 'different'] as const) {
        rig.front.pingMode = mode;
        const port = await freePort();
        out[mode] = await withShell(
          {
            name: `po-${mode}`,
            data: await freshData(ctx, `po-${mode}`),
            args: args(`${rig.front.origin}/`, port),
          },
          async (shell) => {
            const confirm = await shell.waitFor('origin.confirm');
            const { browser, page } = await attach(port, rig.front.origin);
            const r = await invoke(page, 'desktop_hello');
            await sleep(1500);
            expect(
              !r.ok && granted(shell).length === 0,
              `bridge granted with publicOrigin ${mode}`,
            );
            await browser.close();
            return { confirm: confirm.outcome };
          },
        );
      }
      return out;
    } finally {
      rig.front.pingMode = 'pass';
    }
  },

  /** Bridge calls under the node's production CSP: no violation in the page, no report at the node. */
  async csp(ctx) {
    const { rig } = ctx;
    const port = await freePort();
    const reports = async () =>
      (
        (await rig.api(0, '/api/v1/admin/client-errors')).body as {
          errors?: { id: string; kind: string }[];
        }
      ).errors ?? [];
    const before = new Set((await reports()).map((e) => e.id));
    return withShell(
      { name: 'csp', data: await freshData(ctx, 'csp'), args: args(`${rig.front.origin}/`, port) },
      async (shell) => {
        await shell.waitFor('bridge.granted');
        const { browser, context, page } = await attach(port, rig.front.origin);
        await signIn(context, rig, 2);
        await page.addInitScript(() => {
          const seen: { directive: string; blocked: string }[] = [];
          Object.defineProperty(window, '__violations', { value: seen });
          addEventListener('securitypolicyviolation', (e) =>
            seen.push({ directive: e.effectiveDirective, blocked: e.blockedURI }),
          );
        });
        const mark = Date.now();
        await page.goto(`${rig.front.origin}/`);
        await page.waitForSelector('nav', { timeout: 30_000 });
        await shell.waitFor('bridge.hello', (e) => e.t >= mark, 20_000);
        const calls = [
          await invoke(page, 'desktop_set_unread', { count: 3 }),
          await invoke(page, 'desktop_notify', {
            notice: {
              tag: 't1',
              title: 'title',
              body: 'body',
              conversationId: '0193a5b2-7c4d-7e8f-9a0b-1c2d3e4f5a6b',
            },
          }),
          await invoke(page, 'desktop_clear_notifications'),
          await invoke(page, 'desktop_open_external', { url: 'https://example.org/page' }),
          await invoke(page, 'desktop_open_external', { url: 'file:///C:/Windows/win.ini' }),
          await invoke(page, 'desktop_update_status'),
          await invoke(page, 'desktop_update_check'),
          await invoke(page, 'desktop_set_unread', { count: 0 }),
        ];
        expect(
          calls.filter((c) => c.ok).length === 7 && calls[4]?.ok === false,
          `bridge calls: ${JSON.stringify(calls)}`,
        );
        // Commands that are not the bridge's.
        const foreign = [
          await invoke(page, 'local_set_address', { address: 'https://evil.example' }),
          await invoke(page, 'plugin:window|set_title', { label: 'main', value: 'x' }),
          await invoke(page, 'plugin:event|emit', {
            event: 'desktop://open',
            payload: { path: '/x' },
          }),
        ];
        expect(
          foreign.every((c) => !c.ok),
          `a foreign command answered: ${JSON.stringify(foreign)}`,
        );
        await sleep(12_000);
        const violations = await page.evaluate(
          () => (window as unknown as { __violations: unknown[] }).__violations,
        );
        const fresh = (await reports()).filter((e) => !before.has(e.id));
        const recorded = shell
          .entries()
          .filter((e) => e.kind.startsWith('seam.') || e.kind === 'tray.unread');
        await browser.close();
        expect(
          Array.isArray(violations) && violations.length === 0,
          `CSP violations: ${JSON.stringify(violations)}`,
        );
        expect(fresh.length === 0, `reports at the node: ${JSON.stringify(fresh)}`);
        expect(
          recorded.some((e) => e.kind === 'seam.notify'),
          'the notice did not reach the notification seam',
        );
        expect(
          recorded.some((e) => e.kind === 'seam.open-url' && e.url === 'https://example.org/page'),
          'the external link did not reach the opener seam',
        );
        return {
          violations: 0,
          nodeReports: 0,
          foreignErrors: foreign.map((c) => c.error),
          recorded: recorded.map((e) => e.kind),
        };
      },
    );
  },

  /**
   * A link in a message reaches the system's browser unused: for every way the user opens it, the outside address
   * receives no request from the shell before (or after) the hand-over. The links are drawn by the web application
   * itself from a real message; a counting server stands for the outside address (a link that works only once).
   */
  async links(ctx) {
    const { rig } = ctx;
    const port = await freePort();
    const outside = await startSide();
    const conversation = (await conversationsOf(rig, 2))[0];
    expect(conversation !== undefined, 'user 2 has no conversation');
    try {
      return await withShell(
        {
          name: 'links',
          data: await freshData(ctx, 'links'),
          args: args(`${rig.front.origin}/`, port),
        },
        async (shell) => {
          await shell.waitFor('bridge.granted');
          const { browser, context, page } = await attach(port, rig.front.origin);
          await signIn(context, rig, 2);
          const mark = Date.now();
          await page.goto(`${rig.front.origin}/chat/${conversation}`);
          await shell.waitFor('bridge.hello', (e) => e.t >= mark, 30_000);
          const names = ['left', 'keyboard', 'ctrl', 'shift', 'middle'] as const;
          const href = (way: string) => `${outside.origin}/once/${way}?token=${way}-one-time`;
          const field = page.getByRole('textbox', { name: /^(Mesaj yaz|Write a message)$/ });
          const body = names.map((w) => `[${w}](${href(w)})`).join(' ');
          // As the web end-to-end flows send: the field is enabled once the conversation is loaded, and a sent
          // message empties it (a draft typed while the view is still settling can be replaced).
          await waitUntil('the writing field is enabled', () => field.isEnabled(), 30_000);
          await waitUntil(
            'the message is sent',
            async () => {
              if ((await field.inputValue()) !== body) await field.fill(body);
              await field.press('Enter');
              await sleep(500);
              return (await field.inputValue()) === '';
            },
            30_000,
          );
          const link = (way: string) => page.locator(`a[href="${href(way)}"]`).last();
          await link('middle').waitFor({ timeout: 30_000 });
          const drawn = await link('left').evaluate((a) => ({
            target: a.getAttribute('target'),
            rel: a.getAttribute('rel'),
          }));

          const opened = (url: string) =>
            shell.entries().filter((e) => e.kind === 'seam.open-url' && e.url === url).length;
          const observe = async (way: string, url: string, act: () => Promise<void>) => {
            await act();
            // Long enough for a request WebView2 would send after a cancelled navigation or a refused window.
            await sleep(2_000);
            return {
              requests: outside.hits.filter((h) => h.path === `/once/${way}`).length,
              handedOver: opened(url),
              stillOnNode: page.url().startsWith(rig.front.origin),
            };
          };
          const ways: Record<string, Record<string, unknown>> = {};
          ways.left = await observe('left', href('left'), () => link('left').click());
          ways.keyboard = await observe('keyboard', href('keyboard'), async () => {
            await link('keyboard').focus();
            await page.keyboard.press('Enter');
          });
          ways.ctrl = await observe('ctrl', href('ctrl'), () =>
            link('ctrl').click({ modifiers: ['Control'] }),
          );
          ways.shift = await observe('shift', href('shift'), () =>
            link('shift').click({ modifiers: ['Shift'] }),
          );
          ways.middle = await observe('middle', href('middle'), () =>
            link('middle').click({ button: 'middle' }),
          );

          // Not drawn by the application for a message, measured all the same: a same-window link to another
          // origin, and a navigation started by page script. The shell cancels both in NavigationStarting (the
          // document never loads, nothing is handed over); WebView2 may already have sent that one request.
          const plain = `${outside.origin}/once/plain?token=plain-one-time`;
          const scripted = `${outside.origin}/once/script?token=script-one-time`;
          const others: Record<string, Record<string, unknown>> = {};
          others.plain = await observe('plain', plain, async () => {
            await page.evaluate((h) => {
              const a = document.createElement('a');
              a.id = 'plain-link';
              a.href = h;
              a.textContent = 'plain';
              document.body.append(a);
            }, plain);
            await page.locator('#plain-link').click();
          });
          others.script = await observe('script', scripted, async () => {
            await page.evaluate((h) => {
              window.location.href = h;
            }, scripted);
          });
          await browser.close();

          const wrong: string[] = [];
          for (const [way, r] of Object.entries(ways)) {
            if (r.requests !== 0)
              wrong.push(`${way}: ${String(r.requests)} request(s) at the outside address`);
            if (r.handedOver !== 1)
              wrong.push(`${way}: handed over ${String(r.handedOver)} time(s)`);
            if (r.stillOnNode !== true) wrong.push(`${way}: the window left the node`);
          }
          for (const [way, r] of Object.entries(others)) {
            if (typeof r.requests !== 'number' || r.requests > 1)
              wrong.push(`${way}: ${String(r.requests)} request(s) at the outside address`);
            if (r.handedOver !== 0) wrong.push(`${way}: handed over`);
            if (r.stillOnNode !== true) wrong.push(`${way}: the window left the node`);
          }
          const result = { drawn, ways, others, allHits: outside.hits.map((h) => h.path) };
          expect(
            drawn.target === '_blank' && drawn.rel === 'noopener noreferrer',
            `the message link is drawn differently: ${JSON.stringify(drawn)}`,
          );
          expect(wrong.length === 0, `${wrong.join('; ')} ${JSON.stringify(result)}`);
          return result;
        },
      );
    } finally {
      await outside.close();
    }
  },

  /** A ping that fails after a good load (a 503 of a front proxy) is tried again until the origin is pinned. */
  async confirmretry(ctx) {
    const { rig } = ctx;
    rig.front.pingFailures = 2;
    const port = await freePort();
    try {
      return await withShell(
        {
          name: 'confirmretry',
          data: await freshData(ctx, 'confirmretry'),
          args: args(`${rig.front.origin}/`, port),
        },
        async (shell) => {
          const grant = await shell.waitFor('bridge.granted', () => true, 30_000);
          const tries = kinds(shell, 'origin.confirm');
          const retries = kinds(shell, 'origin.confirm-retry');
          expect(
            retries.length === 2 && tries.length === 3,
            `confirmations ${String(tries.length)}, retries ${String(retries.length)}`,
          );
          expect(String(tries.at(-1)?.outcome).startsWith('Pinned'), 'the last try did not pin');
          expect(grant.origin === rig.front.origin, `pinned ${String(grant.origin)}`);
          return {
            outcomes: tries.map((e) => e.outcome),
            firstToGrantMs: Math.round(grant.t - (tries[0]?.t ?? grant.t)),
          };
        },
      );
    } finally {
      rig.front.pingFailures = 0;
    }
  },

  /**
   * An address the user typed: one that answers 404, and a page that is no Yankı node, end on the unreachable page
   * (which offers to change the address); changing it back to the node after a pin was dropped pins the node again
   * in the same run.
   */
  async useraddress(ctx) {
    const { rig } = ctx;
    const side = await startSide();
    const port = await freePort();
    const data = await freshData(ctx, 'useraddress');
    writeFileSync(
      join(data, 'settings.json'),
      JSON.stringify({ serverUrl: `${side.origin}/missing` }),
    );
    try {
      return await withShell(
        { name: 'useraddress', data, args: ['--test-debug-port', String(port)] },
        async (shell) => {
          const refused = await shell.waitFor(
            'nav.done',
            (e) => e.origin === side.origin && e.status === 404,
          );
          await shell.waitFor('page.content', (e) => e.origin === LOCAL && e.t >= refused.t);
          const { browser, context } = await attach(port, LOCAL);
          const pageAt = async (prefix: string) => {
            await waitUntil(`a page at ${prefix}`, () =>
              context.pages().some((pg) => pg.url().startsWith(prefix)),
            );
            const found = context.pages().find((pg) => pg.url().startsWith(prefix));
            expect(found !== undefined, `no page at ${prefix}`);
            return found;
          };
          // The unreachable page reloads the address on its schedule, and setting the address navigates away
          // before the command's answer arrives: a call is retried while the page is being replaced, and setting
          // the address is confirmed from the shell's log. A new `address.user-set` line is found by counting the
          // lines, never by comparing its time with this process's clock: the line is written a few milliseconds after
          // the call (3-11 ms on this machine). That the two clocks disagreed by more than that, making the line look
          // older than the call, is inferred from the logs of the failed runs (the line was there) and was not
          // reproduced here (the two readings differed by 0.5-1.4 ms); counting is right either way. The returned
          // line's time is the shell's own, for the waits that follow it.
          const onLocal = async (cmd: string, a: Record<string, unknown> = {}) => {
            for (let i = 0; ; i++) {
              try {
                return await invoke(await pageAt(LOCAL), cmd, a);
              } catch (error) {
                if (i >= 20 || !String(error).includes('context was destroyed')) throw error;
                await sleep(100);
              }
            }
          };
          const setAddress = async (address: string): Promise<Entry> => {
            const before = kinds(shell, 'address.user-set').length;
            const added = () => kinds(shell, 'address.user-set')[before];
            try {
              await invoke(await pageAt(LOCAL), 'local_set_address', { address });
            } catch (error) {
              if (!String(error).includes('context was destroyed')) throw error;
            }
            if (added() === undefined) {
              // The page was replaced before the command reached the shell: once more.
              await sleep(200);
              if (added() === undefined)
                await onLocal('local_set_address', { address }).catch(() => undefined);
            }
            await waitUntil('a new address.user-set line', () => added() !== undefined, 10_000);
            const line = added();
            expect(line !== undefined, 'no new address.user-set line');
            return line;
          };
          const state = await onLocal('local_state');
          expect(
            state.ok && (state.value as { canChange?: boolean }).canChange === true,
            'the unreachable page does not offer to change the address',
          );
          // The node: pinned.
          await setAddress(`${rig.front.origin}/`);
          const first = await shell.waitFor('bridge.granted');
          // The node goes away; a reload ends on the unreachable page.
          // (Times compared below are the shell's own: a line after the grant, after the new address.)
          await rig.front.down();
          const nodePage = await pageAt(rig.front.origin);
          await nodePage.reload().catch(() => undefined);
          await shell.waitFor('page.content', (e) => e.origin === LOCAL && e.t > first.t);
          // The user types the address of a page that is no Yankı node: the pin goes, the page is not pinned,
          // and the unreachable page comes back.
          const set = await setAddress(`${side.origin}/portal`);
          const reset = await shell.waitFor('origin.reset', (e) => e.t >= set.t);
          const notNode = await shell.waitFor('origin.not-a-node', (e) => e.t >= set.t);
          await shell.waitFor('page.content', (e) => e.origin === LOCAL && e.t >= notNode.t);
          // The node again: pinned anew in the same run, and its page has the bridge.
          await rig.front.up();
          const back = await setAddress(`${rig.front.origin}/`);
          const second = await shell.waitFor('bridge.granted', (e) => e.t >= back.t);
          const node = await pageAt(rig.front.origin);
          await node.waitForLoadState('load');
          const hello = await invoke(node, 'desktop_hello');
          expect(hello.ok, `no bridge after the address changed back: ${String(hello.error)}`);
          await browser.close();
          return {
            firstGrant: first.origin,
            reset: reset.previous,
            notANode: notNode.reason,
            secondGrant: second.origin,
            grants: granted(shell).length,
          };
        },
      );
    } finally {
      await rig.front.up();
      await side.close();
    }
  },

  /** A download lands where the shell chose; an executable type is saved only when the user says yes. */
  async download(ctx) {
    const { rig } = ctx;
    const report = randomBytes(2 * 1024 * 1024);
    const tool = randomBytes(64 * 1024);
    rig.front.files.set('report.bin', { bytes: report, name: 'report.bin' });
    rig.front.files.set('tool.exe', { bytes: tool, name: 'tool.exe' });
    const out: Record<string, unknown> = {};
    for (const answer of ['yes', 'no'] as const) {
      const port = await freePort();
      const target = dir('download', `saved-${answer}`);
      out[answer] = await withShell(
        {
          name: `download-${answer}`,
          data: await freshData(ctx, `download-${answer}`),
          args: args(`${rig.front.origin}/`, port, [
            '--test-download-dir',
            target,
            '--test-download-answer',
            answer,
          ]),
        },
        async (shell) => {
          await shell.waitFor('bridge.granted');
          const { browser, page } = await attach(port, rig.front.origin);
          const click = (path: string) =>
            page.evaluate((href) => {
              const a = document.createElement('a');
              a.href = href;
              a.download = '';
              document.body.append(a);
              a.click();
              a.remove();
            }, path);
          await click('/test-files/report.bin');
          const first = await shell.waitFor('download.finished', () => true, 30_000);
          await click('/test-files/tool.exe');
          const second = await shell.waitFor(
            'download.finished',
            (e) => e.t > first.t || e.id !== first.id,
            40_000,
          );
          await shell.second(['--test-probe']);
          const probe = await shell.waitFor('probe');
          await browser.close();
          const saved = readdirSync(target).map((name) => {
            const bytes = readFileSync(join(target, name));
            return { name, size: bytes.length, sha256: sha256(bytes) };
          });
          const check = kinds(shell, 'download.check').find((e) => e.asked === true);
          const reportFile = saved.find((s) => s.name === 'report.bin');
          expect(
            reportFile?.sha256 === sha256(report),
            'report.bin is not where the shell chose, or differs',
          );
          expect(check !== undefined, 'the user was not asked about the executable');
          if (answer === 'yes')
            expect(
              saved.find((s) => s.name === 'tool.exe')?.sha256 === sha256(tool),
              'tool.exe not saved after yes',
            );
          else expect(!saved.some((s) => s.name.startsWith('tool')), 'tool.exe saved after no');
          expect(probe.defaultDownloadDialogOpen === 0, "WebView2's own download window opened");
          return {
            saved: saved.map((s) => s.name),
            first: { completed: first.completed, path: first.path },
            second: { completed: second.completed, interruptReason: second.interruptReason },
            check,
          };
        },
      );
    }
    return out;
  },

  /**
   * Single instance, the tray counter, the window state, and a show that does not take the focus (with
   * `DESKTOP_REAL_FOCUS=1`: with another program in front, see `REAL_FOCUS`).
   */
  async basics(ctx) {
    // Its second half shows the window on screen (the updater's relaunch, at its saved place): only on a desktop of the
    // harness's own (the lead's decision after m5-shell-media; the harness refuses it elsewhere).
    if (!OWN_DESKTOP)
      return {
        skipped:
          'shows the window on screen: runs only on a desktop of the harness (the CI runner, DESKTOP_REAL_FOCUS=1); this machine is not one',
      };
    const { rig } = ctx;
    const data = await freshData(ctx, 'basics');
    const other = join(ctx.out, 'basics-other');
    rmSync(other, { recursive: true, force: true });
    const port = await freePort();
    const r: Record<string, unknown> = {};
    let stage: Stage | undefined;
    try {
      r.first = await withShell(
        { name: 'basics-1', data, args: args(`${rig.front.origin}/`, port) },
        async (shell) => {
          await shell.waitFor('bridge.granted');
          const { browser, context, page } = await attach(port, rig.front.origin);
          await signIn(context, rig, 0);
          const signedIn = Date.now();
          await page.goto(`${rig.front.origin}/`);
          await page.waitForSelector('nav', { timeout: 30_000 });
          await shell.waitFor('bridge.hello', (e) => e.t >= signedIn, 20_000);
          // Single instance: a second launch with another data folder hands over and exits; it starts no WebView2.
          const started = Date.now();
          const code = await shell.second(['--test-data-dir', other]);
          const forwarded = await shell.waitFor('instance.second', (e) => e.t >= started);
          expect(code === 0, `second launch exited with ${String(code)}`);
          expect(
            !existsSync(join(other, 'WebView2')),
            'the second launch created a WebView2 profile',
          );
          // Tray counter and taskbar mark, through the bridge.
          for (const count of [4, 12, 0]) {
            const c = await invoke(page, 'desktop_set_unread', { count });
            expect(c.ok, `set_unread ${String(count)}: ${String(c.error)}`);
            await shell.waitFor('tray.unread', (e) => e.count === count && e.t >= started);
          }
          // A `yanki://` link handed over by a second launch (the Windows registration itself is the
          // installer's): the page opens the conversation; a link naming anything else is refused.
          const conversation = (await conversationsOf(rig, 0))[0] ?? '';
          await shell.second(['--open-link', `yanki://chat/${conversation}`]);
          const opened = await shell.waitFor('open.page', (e) => e.t >= started);
          await page.waitForURL((u) => u.pathname === `/chat/${conversation}`);
          await shell.second(['--open-link', 'yanki://evil.example/chat']);
          await shell.waitFor('link.refused', (e) => e.t >= started);
          // Window state.
          await shell.second(['--test-bounds', '120,140,900,640']);
          await shell.waitFor('test.bounds');
          await sleep(500);
          await browser.close();
          // On a desktop of our own, another program in front before the window is shown again: this hidden shell's
          // probe says that it holds the foreground.
          if (REAL_FOCUS) stage = await otherProgramInFront(shell);
          return {
            secondLaunchMs: Date.now() - started,
            forwarded: forwarded.kind,
            linkOpened: opened.kind,
            ...(stage === undefined ? {} : { inFront: stage.describe() }),
          };
        },
      );
      const state = JSON.parse(readFileSync(join(data, 'window-state.json'), 'utf8')) as Record<
        string,
        unknown
      >;
      expect(
        state.x === 120 && state.y === 140 && state.w === 900 && state.h === 640,
        `saved ${JSON.stringify(state)}`,
      );
      // Relaunched by the updater (the switch the installer passes, the hand-over's record as the shell leaves it,
      // the window shown at the hand-over), briefly visible: the window comes back where it was and is shown without
      // taking the focus. A start a person made asks for the foreground by design (ui::first_paint_cause): it is not
      // judged here.
      r.second = await withShell(
        {
          name: 'basics-2',
          data,
          args: [...updaterRelaunch(data), '--test-installed-url', `${rig.front.origin}/`],
          visible: true,
        },
        async (shell) => {
          const restored = await shell.waitFor('window.restored');
          const applied = await shell.waitFor('update.applied');
          relaunchedByUpdater(shell);
          const shown = await shell.waitFor('window.shown', () => true, 30_000);
          await shell.second(['--test-probe']);
          const probe = await shell.waitFor('probe');
          expect(
            shown.activate === false,
            `the shell activated its own window | ${focusTrace(shell)}`,
          );
          judgeShown(probe, stage, shell);
          const size = probe.size as number[];
          const position = probe.position as number[];
          expect(
            position[0] === 120 && position[1] === 140 && size[0] === 900 && size[1] === 640,
            'not restored',
          );
          return { restored, applied: applied.version, probe };
        },
      );
      // Closed maximized (the usual state of a chat window): shown maximized, still without taking the focus, and
      // the saved rectangle is kept for "restore". With a stage, the second run's judgement has just seen the
      // program still in front.
      writeFileSync(
        join(data, 'window-state.json'),
        JSON.stringify({ x: 120, y: 140, w: 900, h: 640, maximized: true }),
      );
      r.third = await withShell(
        {
          name: 'basics-3',
          data,
          args: [...updaterRelaunch(data), '--test-installed-url', `${rig.front.origin}/`],
          visible: true,
        },
        async (shell) => {
          await shell.waitFor('update.applied');
          relaunchedByUpdater(shell);
          const shown = await shell.waitFor('window.shown', () => true, 30_000);
          await shell.second(['--test-probe']);
          const probe = await shell.waitFor('probe');
          expect(
            shown.activate === false && shown.maximized === true,
            `shown ${JSON.stringify(shown)} | ${focusTrace(shell)}`,
          );
          judgeShown(probe, stage, shell);
          expect(probe.zoomed === true, `not maximized: ${JSON.stringify(probe)}`);
          return { shown, probe };
        },
      );
      const after = JSON.parse(readFileSync(join(data, 'window-state.json'), 'utf8')) as Record<
        string,
        unknown
      >;
      expect(
        after.maximized === true && after.x === 120 && after.y === 140 && after.w === 900,
        `saved after the maximized run ${JSON.stringify(after)}`,
      );
      return { ...r, windowState: state, maximizedState: after };
    } finally {
      stage?.end();
    }
  },

  /** What WebView2 tries to reach besides the node (T1 (c)), and the shell's ping going through WebView2's stack. */
  async network(ctx) {
    const { rig } = ctx;
    const proxy = await startForwardProxy();
    const port = await freePort();
    // With the shell's WinHTTP resolver (policy.rs) WebView2 ignores a command-line proxy altogether (observed: nothing
    // reached the proxy), so this run takes WebView2's own resolver back; which services WebView2 calls does not
    // depend on the resolver. The loopback exception is taken away: the node's traffic, the shell's ping included,
    // passes the proxy, and everything else is refused there and recorded.
    const extra = [
      '--test-own-proxy-resolver',
      '--test-proxy-server',
      `127.0.0.1:${String(proxy.port)}`,
      '--test-proxy-bypass',
      '<-loopback>',
    ];
    try {
      return await withShell(
        {
          name: 'network',
          data: await freshData(ctx, 'network'),
          args: args(`${rig.front.origin}/`, port, extra),
        },
        async (shell) => {
          const grant = await shell.waitFor('bridge.granted', () => true, 60_000);
          const shellPing = rig.front.pings.find(
            (p) => p.at >= shell.spawnedAt && !p.cookie && p.at <= grant.t,
          );
          expect(
            shellPing?.via === 'test-proxy',
            "the shell's ping did not go through WebView2's proxy",
          );
          const { browser, context, page } = await attach(port, rig.front.origin);
          await signIn(context, rig, 3);
          await page.goto(`${rig.front.origin}/`);
          await page.waitForSelector('nav', { timeout: 30_000 });
          await browser.close();
          // Long enough for the background services a fresh profile starts.
          await sleep(45_000);
          return {
            ping: { via: shellPing.via, fetchMode: shellPing.fetchMode, cookie: shellPing.cookie },
            refusedHosts: [...new Set(proxy.refused.map((r) => r.host))].sort((a, b) =>
              a < b ? -1 : 1,
            ),
            refusedCount: proxy.refused.length,
            forwardedCount: proxy.forwarded.length,
          };
        },
      );
    } finally {
      await proxy.close();
    }
  },

  /** Start-up: process start to the first painted message row, cold and warm; memory after five conversations. */
  async startup(ctx) {
    return measureBudgets(ctx, { cold: true });
  },

  /** The ~0.95 s start-up stall of the study: navigation start to the first response, per proxy resolution kind. */
  async stall(ctx) {
    const { rig } = ctx;
    const template = await signedInTemplate(ctx, 'stall-template', 5);
    // The shell passes --use-system-proxy-resolver; `webview2-resolver` takes it away, `no-proxy` drops proxies.
    const variants: Record<string, string[]> = {
      shell: [],
      'webview2-resolver': ['--test-own-proxy-resolver'],
      'no-proxy': ['--test-own-proxy-resolver', '--test-browser-arg', '--no-proxy-server'],
    };
    const runs: Record<string, { navToContentMs: number; startToFirstPaintMs: number }[]> = {};
    const rounds = Number(process.env.DESKTOP_STALL_ROUNDS ?? '8');
    for (let i = 0; i < rounds; i++) {
      for (const [name, extra] of Object.entries(variants)) {
        const data = join(ctx.out, `stall-${name}`);
        rmSync(data, { recursive: true, force: true });
        cpSync(template, data, { recursive: true });
        const measured = await withShell(
          {
            name: `stall-${name}-${String(i)}`,
            data,
            args: ['--test-installed-url', `${rig.front.origin}/`, ...extra],
          },
          async (shell) => {
            const paint = await shell.waitFor(
              'page.first-paint',
              (e) => e.origin === rig.front.origin,
              60_000,
            );
            const start = kinds(shell, 'process.start')[0];
            const nav = kinds(shell, 'nav.start').find((e) => e.origin === rig.front.origin);
            const content = kinds(shell, 'page.content').find((e) => e.origin === rig.front.origin);
            expect(
              start !== undefined && nav !== undefined && content !== undefined,
              'start-up events missing',
            );
            return {
              navToContentMs: Math.round(content.t - nav.t),
              startToFirstPaintMs: Math.round(paint.t - start.t),
            };
          },
        );
        (runs[name] ??= []).push(measured);
      }
    }
    const summary = Object.fromEntries(
      Object.entries(runs).map(([name, list]) => [
        name,
        {
          navToContentMedian: median(list.map((r) => r.navToContentMs)),
          navToContentMax: Math.max(...list.map((r) => r.navToContentMs)),
          over500: list.filter((r) => r.navToContentMs > 500).length,
          firstPaintMedian: median(list.map((r) => r.startToFirstPaintMs)),
        },
      ]),
    );
    return { rounds, summary, runs, proxyAutoDetect: await proxyAutoDetect() };
  },
};

/** The machine's "automatically detect settings" (read only): byte 8 of DefaultConnectionSettings, flag 0x08. */
async function proxyAutoDetect(): Promise<boolean | null> {
  const script =
    "$b=(Get-ItemProperty 'HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings\\Connections').DefaultConnectionSettings; if ($b) { [int]$b[8] } else { -1 }";
  const out = await new Promise<string>((ok) => {
    const ps = spawn('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', script], {
      windowsHide: true,
    });
    let text = '';
    ps.stdout.on('data', (d: Buffer) => (text += d.toString()));
    ps.on('exit', () => {
      ok(text);
    });
    ps.on('error', () => {
      ok('');
    });
  });
  const flags = Number.parseInt(out.trim(), 10);
  return Number.isNaN(flags) || flags < 0 ? null : (flags & 0x08) !== 0;
}
