// The shell's fall-back from the system proxy resolver switch (src-tauri/src/resolver.rs; README, "Proxy çözümleyicisi
// ve geri çekilme") and a shell that cannot create its web view (instance.rs).
//
// `fallback`: the real failure (the engine's resolver process dying at its start, docs/m4-measurements.md 14.2) cannot
// be produced here, so the test build is given `--test-stuck-pac <url>`: where the switch would be passed, the engine
// gets the address of a proxy script this harness serves and never answers. The engine then really waits in proxy
// resolution (its own fetch of the script, up to 30 s), while Windows (WinHTTP) reaches the node directly. The
// scenario shows: the fall-back on the deadline, the page loading after it with the session and the local data written
// before, the record; a second start without the switch at once; policy 1 trying again; another runtime version trying
// again; policy 0 doing none of it; a node Windows cannot reach either giving no fall-back; and the event trigger with
// the real switch: a slow page is not a fall-back, the resolver process killed while the page waits is one.
//
// `nowebview`: the web view's creation fails for real (a file where the profile folder goes: WebView2's creation then
// never ends, or ends with an error), and a first instance whose UI thread answers nothing receives `--quit`.
import { spawn } from 'node:child_process';
import { cpSync, existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import type { Socket } from 'node:net';
import { join, resolve } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { freePort } from '../../web/e2e/rig/server.ts';
import { signedInTemplate } from './budgets.ts';
import { attach, expect, Failure, launchShell, waitUntil, withShell } from './lib.ts';
import type { Entry, Shell } from './lib.ts';
import type { Context } from './scenarios.ts';

const RECORD = 'proxy-resolver.json';
const MARK = 'yanki-resolver-fallback-mark';

interface Stuck {
  readonly url: string;
  readonly hits: number[];
  close(): Promise<void>;
}

/** A proxy script address that takes the connection and never answers. */
async function startStuckPac(): Promise<Stuck> {
  const sockets = new Set<Socket>();
  const hits: number[] = [];
  const server = createServer(() => {
    hits.push(Date.now());
  });
  server.on('connection', (s) => {
    sockets.add(s);
    s.on('close', () => sockets.delete(s));
  });
  const port = await freePort();
  await new Promise<void>((ok) => server.listen(port, '127.0.0.1', ok));
  return {
    url: `http://127.0.0.1:${String(port)}/never.pac`,
    hits,
    async close() {
      for (const s of sockets) s.destroy();
      await new Promise<void>((ok) =>
        server.close(() => {
          ok();
        }),
      );
    },
  };
}

const kinds = (shell: Shell, kind: string) => shell.entries().filter((e) => e.kind === kind);
const first = (shell: Shell, kind: string) => kinds(shell, kind)[0];

function powershell(script: string): Promise<string> {
  return new Promise<string>((ok) => {
    const ps = spawn('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', script], {
      windowsHide: true,
    });
    let text = '';
    ps.stdout.on('data', (d: Buffer) => (text += d.toString()));
    ps.on('close', () => {
      ok(text);
    });
    ps.on('error', () => {
      ok('');
    });
  });
}

/** The WebView2 processes whose command line names `profile` (and `also`, when given), by pid. */
async function webviewProcesses(profile: string, also?: string): Promise<number[]> {
  const out = await powershell(
    "Get-CimInstance Win32_Process -Filter \"Name='msedgewebview2.exe'\" | ForEach-Object { [string]$_.ProcessId + ' ' + $_.CommandLine }",
  );
  const needle = resolve(profile).toLowerCase();
  return out
    .split(/\r?\n/)
    .filter((l) => l.toLowerCase().includes(needle) && (also === undefined || l.includes(also)))
    .map((l) => Number(l.trim().split(' ')[0]))
    .filter((pid) => Number.isInteger(pid) && pid > 0);
}

function kill(pids: readonly number[]): void {
  for (const pid of pids) {
    try {
      process.kill(pid);
    } catch {
      // Gone already.
    }
  }
}

function readRecord(data: string): { runtime?: string; trigger?: string } | undefined {
  const path = join(data, RECORD);
  return existsSync(path)
    ? (JSON.parse(readFileSync(path, 'utf8')) as { runtime?: string; trigger?: string })
    : undefined;
}

function copyOf(template: string, to: string): string {
  rmSync(to, { recursive: true, force: true });
  cpSync(template, to, { recursive: true });
  return to;
}

/** The page on the node after the start: signed in (the application's navigation is drawn) and the mark still there. */
async function sessionAndMark(
  port: number,
  origin: string,
): Promise<{ signedIn: boolean; mark: string | null }> {
  const { browser, page } = await attach(port, origin);
  try {
    const signedIn = await page
      .waitForSelector('nav', { timeout: 30_000 })
      .then(() => true)
      .catch(() => false);
    const mark = await page.evaluate((m) => localStorage.getItem(m), MARK);
    return { signedIn, mark };
  } finally {
    await browser.close();
  }
}

const loadedOn = (origin: string) => (e: Entry) => e.completion === 'Loaded' && e.origin === origin;

/** Starts, fall-back, rebuild and load of a run that fell back (ms from the process start). */
function fallBackTimes(shell: Shell, origin: string): Record<string, number> {
  const start = first(shell, 'process.start');
  const fell = first(shell, 'proxy-resolver.fallback');
  const rebuilt = first(shell, 'proxy-resolver.rebuilt');
  const loaded = kinds(shell, 'nav.done').find(loadedOn(origin));
  expect(start && fell && rebuilt && loaded, 'fall-back events missing');
  return {
    fallBackMs: Math.round(fell.t - start.t),
    rebuiltMs: Math.round(rebuilt.t - start.t),
    loadedMs: Math.round(loaded.t - start.t),
  };
}

export async function fallbackScenario(ctx: Context): Promise<Record<string, unknown>> {
  const { rig } = ctx;
  const origin = rig.front.origin;
  const stuck = await startStuckPac();
  const result: Record<string, unknown> = {
    stuckPac: 'a proxy script address that never answers (test build only)',
  };
  try {
    // A signed-in profile with a mark in the page's local data, written before any of the runs below.
    const template = await signedInTemplate(ctx, 'fb-template', 4, async (page) => {
      await page.evaluate((m) => {
        localStorage.setItem(m, 'before');
      }, MARK);
    });
    const data = copyOf(template, join(ctx.out, 'fb'));
    const args = async (extra: readonly string[] = []) => [
      '--test-installed-url',
      `${origin}/`,
      '--test-debug-port',
      String(await freePort()),
      '--test-stuck-pac',
      stuck.url,
      ...extra,
    ];
    const portOf = (a: readonly string[]) => Number(a[a.indexOf('--test-debug-port') + 1]);

    // 1. The affected start: the engine waits in proxy resolution, Windows reaches the node: fall back on the deadline.
    const a1 = await args();
    result.affected = await withShell({ name: 'fb-affected', data, args: a1 }, async (shell) => {
      const fell = await shell.waitFor('proxy-resolver.fallback', () => true, 30_000);
      const built = kinds(shell, 'window.built');
      expect(
        built[0]?.systemProxyResolver === true,
        `the first web view had no switch: ${JSON.stringify(built)}`,
      );
      expect(fell.trigger === 'deadline', `trigger ${String(fell.trigger)}`);
      const windows = fell.windows as { status?: number } | undefined;
      expect(
        typeof windows?.status === 'number' && windows.status >= 200 && windows.status < 300,
        `Windows did not get the ping: ${JSON.stringify(fell)}`,
      );
      expect(fell.engine === 'Silent', `the engine sent the request: ${JSON.stringify(fell)}`);
      // The engine was really stuck: it asked for the proxy script, and nothing of it reached the node; the only
      // request at the node before the fall-back is the shell's own through Windows.
      expect(stuck.hits.length > 0, 'the engine never asked for the proxy script');
      const before = rig.front.requests.filter((r) => r.at >= shell.spawnedAt && r.at <= fell.t);
      expect(
        before.length >= 1 &&
          before.every(
            (r) => r.path === '/api/v1/ping' && (r.agent ?? '').startsWith('Yanki-Desktop/'),
          ),
        `requests at the node before the fall-back: ${JSON.stringify(before)}`,
      );
      await shell.waitFor('proxy-resolver.rebuilt', () => true, 30_000);
      const loaded = await shell.waitFor(
        'nav.done',
        (e) => loadedOn(origin)(e) && e.t > fell.t,
        30_000,
      );
      const again = kinds(shell, 'window.built');
      expect(
        again.length === 2 && again[1]?.systemProxyResolver === false,
        `the second web view: ${JSON.stringify(again)}`,
      );
      await shell.waitFor('bridge.granted', () => true, 30_000);
      const kept = await sessionAndMark(portOf(a1), origin);
      expect(kept.signedIn, 'the session was lost across the fall-back');
      expect(
        kept.mark === 'before',
        `the local data was lost across the fall-back: ${String(kept.mark)}`,
      );
      const record = readRecord(data);
      expect(
        record?.trigger === 'deadline' &&
          typeof record.runtime === 'string' &&
          record.runtime !== '',
        `the record: ${JSON.stringify(record)}`,
      );
      // Hidden throughout (a test run never shows), and one fall-back only.
      expect(kinds(shell, 'proxy-resolver.fallback').length === 1, 'more than one fall-back');
      expect(kinds(shell, 'window.shown').length === 0, 'a window was shown');
      return {
        ...fallBackTimes(shell, origin),
        loadedAfterFallBackMs: Math.round(loaded.t - fell.t),
        windows: fell.windows,
        record,
        session: kept,
      };
    });

    // 2. The second start: no switch at once, said in the log, nothing waits.
    result.second = await withShell(
      { name: 'fb-second', data, args: await args() },
      async (shell) => {
        const skipped = await shell.waitFor('proxy-resolver.skipped', () => true, 15_000);
        const loaded = await shell.waitFor('nav.done', loadedOn(origin), 30_000);
        const built = kinds(shell, 'window.built');
        expect(
          built.length === 1 && built[0]?.systemProxyResolver === false,
          `built ${JSON.stringify(built)}`,
        );
        expect(kinds(shell, 'proxy-resolver.fallback').length === 0, 'fell back again');
        const start = first(shell, 'process.start');
        expect(start !== undefined, 'no process.start');
        return { skipped, loadedMs: Math.round(loaded.t - start.t) };
      },
    );

    // 3. Policy 1: the record is ignored, the switch is tried (and here falls back again).
    result.policyOne = await withShell(
      { name: 'fb-policy1', data, args: await args(['--test-proxy-resolver-policy', '1']) },
      async (shell) => {
        const ignored = await shell.waitFor('proxy-resolver.record-ignored', () => true, 15_000);
        const built = await shell.waitFor('window.built');
        expect(built.systemProxyResolver === true, 'policy 1 did not try the switch');
        await shell.waitFor('proxy-resolver.fallback', () => true, 30_000);
        await shell.waitFor('nav.done', loadedOn(origin), 30_000);
        return { ignored, ...fallBackTimes(shell, origin) };
      },
    );

    // 4. Another runtime version in the record: the switch is tried again.
    const record = readRecord(data);
    writeFileSync(join(data, RECORD), JSON.stringify({ ...record, runtime: '1.0.0.0' }));
    result.runtimeChanged = await withShell(
      { name: 'fb-runtime', data, args: await args() },
      async (shell) => {
        const retry = await shell.waitFor('proxy-resolver.retry', () => true, 15_000);
        expect(retry.recorded === '1.0.0.0', `retry ${JSON.stringify(retry)}`);
        await shell.waitFor('proxy-resolver.fallback', () => true, 30_000);
        await shell.waitFor('nav.done', loadedOn(origin), 30_000);
        expect(readRecord(data)?.runtime === record?.runtime, 'the record was not written anew');
        return { retry };
      },
    );

    // 5. Policy 0: nothing of this runs (the switch is not given, so neither is the stuck seam).
    const off = copyOf(template, join(ctx.out, 'fb-off'));
    result.policyZero = await withShell(
      { name: 'fb-policy0', data: off, args: await args(['--test-proxy-resolver-policy', '0']) },
      async (shell) => {
        await shell.waitFor('policy.proxy-resolver', (e) => e.system === false, 15_000);
        await shell.waitFor('nav.done', loadedOn(origin), 30_000);
        await sleep(5_000);
        const lines = shell.entries().filter((e) => e.kind.startsWith('proxy-resolver.'));
        expect(lines.length === 0, `resolver lines with policy 0: ${JSON.stringify(lines)}`);
        expect(
          stuckAfter(stuck, shell.spawnedAt) === 0,
          'the engine was given the stuck seam with policy 0',
        );
        expect(readRecord(off) === undefined, 'a record with policy 0');
        return { built: first(shell, 'window.built') };
      },
    );

    // 6. A node Windows cannot reach either (nothing listens): no fall-back, no record; the engine's own error then
    //    gives today's unreachable page.
    const closed = await freePort();
    const net = join(ctx.out, 'fb-net');
    rmSync(net, { recursive: true, force: true });
    result.unreachable = await withShell(
      {
        name: 'fb-unreachable',
        data: net,
        args: [
          '--test-installed-url',
          `http://127.0.0.1:${String(closed)}/`,
          '--test-stuck-pac',
          stuck.url,
        ],
      },
      async (shell) => {
        const check = await shell.waitFor('proxy-resolver.check', () => true, 30_000);
        expect(check.verdict === 'Network', `check ${JSON.stringify(check)}`);
        // The engine's own wait for the proxy script ends (about 30 s) and its error shows the unreachable page.
        const failed = await shell.waitFor('nav.done', (e) => e.completion === 'Failed', 60_000);
        await shell.waitFor(
          'page.content',
          (e) => e.origin === 'http://tauri.localhost' && e.t >= failed.t,
          15_000,
        );
        expect(
          kinds(shell, 'proxy-resolver.fallback').length === 0,
          'fell back for a network matter',
        );
        expect(readRecord(net) === undefined, 'a record for a network matter');
        return {
          check,
          checks: kinds(shell, 'proxy-resolver.check').length,
          failedAfterMs: Math.round(failed.t - shell.spawnedAt),
        };
      },
    );

    // 7. The event, with the real switch: a slow page is not a fall-back (the engine sent its request); the
    //    resolver process killed while the page still waits is one, at once.
    const ev = copyOf(template, join(ctx.out, 'fb-event'));
    rig.front.pageDelays = 1;
    rig.front.pageDelayMs = 15_000;
    try {
      const a7 = [
        '--test-installed-url',
        `${origin}/`,
        '--test-debug-port',
        String(await freePort()),
      ];
      result.event = await withShell({ name: 'fb-event', data: ev, args: a7 }, async (shell) => {
        const slow = await shell.waitFor('proxy-resolver.check', () => true, 15_000);
        expect(slow.verdict === 'EngineSent', `a slow page: ${JSON.stringify(slow)}`);
        const resolver = await webviewProcesses(join(ev, 'WebView2'), 'proxy_resolver');
        if (resolver.length === 0)
          throw new Failure(
            'no proxy resolver process of this profile to end (the switch starts one per browser)',
          );
        const killedAt = Date.now();
        kill(resolver);
        const failed = await shell.waitFor(
          'webview.process-failed',
          (e) => e.t >= killedAt - 50,
          10_000,
        );
        const fell = await shell.waitFor('proxy-resolver.fallback', () => true, 10_000);
        expect(fell.trigger === 'event', `trigger ${JSON.stringify(fell)}`);
        await shell.waitFor('proxy-resolver.rebuilt', () => true, 30_000);
        await shell.waitFor('nav.done', (e) => loadedOn(origin)(e) && e.t > fell.t, 30_000);
        expect(readRecord(ev)?.trigger === 'event', 'no record of the event');
        return {
          slowPageCheck: slow,
          processFailed: failed,
          fallBackAfterKillMs: Math.round(fell.t - killedAt),
        };
      });
    } finally {
      rig.front.pageDelays = 0;
    }
    return result;
  } finally {
    await stuck.close();
  }
}

function stuckAfter(stuck: Stuck, at: number): number {
  return stuck.hits.filter((t) => t >= at).length;
}

export async function nowebviewScenario(ctx: Context): Promise<Record<string, unknown>> {
  const result: Record<string, unknown> = {};
  // 1. A file where the profile folder goes: the creation fails (or never ends: bounded by the test's 5 s).
  const data = join(ctx.out, 'nw');
  rmSync(data, { recursive: true, force: true });
  mkdirSync(data, { recursive: true });
  writeFileSync(join(data, 'WebView2'), 'not a folder');
  const shell = await launchShell({
    name: 'nw-create',
    data,
    args: ['--test-installed-url', 'http://127.0.0.1:9/', '--test-create-bound-ms', '5000'],
  });
  try {
    await waitUntil('the shell ends', () => shell.exitCode() !== null, 30_000);
    const line = first(shell, 'webview.create-failed');
    expect(shell.exitCode() === 3, `exit code ${String(shell.exitCode())}`);
    expect(
      line?.step === 'startup',
      `no webview.create-failed line: ${JSON.stringify(shell.entries())}`,
    );
    result.creation = { exitCode: shell.exitCode(), line };
  } finally {
    // WebView2's browser process of that profile does not end with its host when its creation never ended.
    for (let i = 0; i < 20; i++) {
      const left = await webviewProcesses(join(data, 'WebView2'));
      if (left.length === 0) break;
      kill(left);
      await sleep(250);
    }
  }

  // 2. A first instance whose UI thread answers nothing: `--quit` returns within its bound, with its own line.
  const busy = join(ctx.out, 'nw-busy');
  rmSync(busy, { recursive: true, force: true });
  result.handOver = await withShell(
    {
      name: 'nw-busy',
      data: busy,
      args: ['--test-installed-url', 'http://127.0.0.1:9/', '--test-hang-ui-ms', '15000'],
    },
    async (running) => {
      await running.waitFor('test.hang', () => true, 15_000);
      const at = Date.now();
      const code = await running.second(['--quit'], 30_000);
      const ms = Date.now() - at;
      const timeout = await running.waitFor('instance.handoff-timeout', (e) => e.t >= at, 5_000);
      expect(code === 4, `--quit ended with ${String(code)}`);
      expect(ms < 12_000, `--quit took ${String(ms)} ms`);
      // The first instance goes on once its thread is free (withShell asks it to quit then).
      await running.waitFor('window.built', () => true, 30_000);
      return { exitCode: code, ms, line: timeout };
    },
  );
  if (!existsSync(join(busy, 'logs'))) throw new Failure('no log of the busy run');
  return result;
}
