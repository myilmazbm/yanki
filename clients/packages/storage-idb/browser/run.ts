// Runs the storage conformance suite and a crash-durability check of the IndexedDB adapter on an
// installed Edge or Chrome (docs/client-core.md "Depolama sözleşmesi v1"). Nothing is downloaded:
// the page is bundled with esbuild, served from 127.0.0.1 and opened in a headless browser with a
// throw-away profile. Usage: pnpm --filter @yanki/storage-idb test:browser [--browser edge|chrome|<exe>]
// [--crash-rounds 3] [--crash-after 300] [--tamper]. Exit code: 0 passed, 1 failed, 3 no browser, 4 error.
import { spawn, spawnSync } from 'node:child_process';
import type { ChildProcess } from 'node:child_process';
import { existsSync, mkdtempSync, rmSync } from 'node:fs';
import { createServer } from 'node:http';
import type { IncomingMessage, ServerResponse } from 'node:http';
import type { AddressInfo } from 'node:net';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { build } from 'esbuild';

const packageRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..');

interface Options {
  browser: string | undefined;
  crashRounds: number;
  crashAfter: number;
  /** Remove one surviving row behind the adapter's back before the check: the check must fail. */
  tamper: boolean;
}

function parse(argv: readonly string[]): Options {
  const options: Options = {
    browser: process.env.YANKI_BROWSER,
    crashRounds: 3,
    crashAfter: 300,
    tamper: false,
  };
  for (let i = 0; i < argv.length; i += 2) {
    if (argv[i] === '--tamper') {
      options.tamper = true;
      i--;
      continue;
    }
    const value = argv[i + 1];
    if (value === undefined) throw new Error(`${argv[i] ?? ''} needs a value`);
    if (argv[i] === '--browser') options.browser = value;
    else if (argv[i] === '--crash-rounds') options.crashRounds = Number.parseInt(value, 10);
    else if (argv[i] === '--crash-after') options.crashAfter = Number.parseInt(value, 10);
    else throw new Error(`unknown option ${argv[i] ?? ''}`);
  }
  return options;
}

/** The installed browser to drive: a path, or `edge` / `chrome` from their standard locations. */
function findBrowser(choice: string | undefined): string | undefined {
  const programFiles = [process.env['ProgramFiles(x86)'], process.env.ProgramFiles].filter(
    (p): p is string => p !== undefined,
  );
  const edge = programFiles.map((p) => join(p, 'Microsoft', 'Edge', 'Application', 'msedge.exe'));
  const chrome = programFiles.map((p) => join(p, 'Google', 'Chrome', 'Application', 'chrome.exe'));
  const linux = ['/usr/bin/microsoft-edge', '/usr/bin/google-chrome', '/usr/bin/chromium'];
  const candidates =
    choice === undefined
      ? [...edge, ...chrome, ...linux]
      : choice === 'edge'
        ? edge
        : choice === 'chrome'
          ? chrome
          : [choice];
  return candidates.find((path) => existsSync(path));
}

type Posted = Record<string, unknown>;

/** Serves the page and collects what it posts. */
async function startServer(script: string): Promise<{
  origin: string;
  next: (path: string, accept: (body: Posted) => boolean, timeoutMs: number) => Promise<Posted>;
  close: () => void;
}> {
  const waiters: {
    path: string;
    accept: (body: Posted) => boolean;
    resolve: (b: Posted) => void;
  }[] = [];
  const handle = (request: IncomingMessage, response: ServerResponse): void => {
    const url = new URL(request.url ?? '/', 'http://127.0.0.1');
    if (request.method === 'GET' && url.pathname === '/') {
      response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      response.end(
        '<!doctype html><meta charset="utf-8"><script type="module" src="/page.js"></script>',
      );
      return;
    }
    if (request.method === 'GET' && url.pathname === '/page.js') {
      response.writeHead(200, { 'Content-Type': 'text/javascript; charset=utf-8' });
      response.end(script);
      return;
    }
    if (request.method === 'POST') {
      const chunks: Buffer[] = [];
      request.on('data', (chunk: Buffer) => chunks.push(chunk));
      request.on('end', () => {
        response.writeHead(204).end();
        const body = JSON.parse(Buffer.concat(chunks).toString('utf8')) as Posted;
        for (const waiter of [...waiters]) {
          if (waiter.path === url.pathname && waiter.accept(body)) {
            waiters.splice(waiters.indexOf(waiter), 1);
            waiter.resolve(body);
          }
        }
      });
      return;
    }
    response.writeHead(404).end();
  };
  const server = createServer(handle);
  await new Promise<void>((done) => server.listen(0, '127.0.0.1', done));
  const { port } = server.address() as AddressInfo;
  return {
    origin: `http://127.0.0.1:${port.toString()}`,
    next: (path, accept, timeoutMs) =>
      new Promise<Posted>((done, fail) => {
        const timer = setTimeout(() => {
          fail(new Error(`nothing on ${path} within ${timeoutMs.toString()} ms`));
        }, timeoutMs);
        waiters.push({
          path,
          accept,
          resolve: (body) => {
            clearTimeout(timer);
            done(body);
          },
        });
      }),
    close: () => {
      server.close();
      server.closeAllConnections();
    },
  };
}

function launch(browser: string, profile: string, url: string): ChildProcess {
  return spawn(
    browser,
    [
      '--headless=new',
      `--user-data-dir=${profile}`,
      '--no-first-run',
      '--no-default-browser-check',
      '--disable-extensions',
      '--disable-sync',
      '--disable-background-networking',
      '--disable-component-update',
      '--disable-default-apps',
      url,
    ],
    { stdio: 'ignore', detached: process.platform !== 'win32', windowsHide: true },
  );
}

/** Kills the browser's whole process tree at once (TerminateProcess on Windows): a crash. */
async function killTree(child: ChildProcess): Promise<void> {
  const exited = new Promise<void>((done) => {
    if (child.exitCode !== null || child.signalCode !== null) done();
    else
      child.once('exit', () => {
        done();
      });
  });
  if (child.pid !== undefined) {
    if (process.platform === 'win32') {
      spawnSync('taskkill', ['/F', '/T', '/PID', child.pid.toString()], { stdio: 'ignore' });
    } else {
      process.kill(-child.pid, 'SIGKILL');
    }
  }
  await exited;
}

async function removeProfile(profile: string): Promise<void> {
  for (let attempt = 0; ; attempt++) {
    try {
      rmSync(profile, { recursive: true, force: true });
      return;
    } catch (error) {
      // A child process of the browser may hold a file for a moment after the kill.
      if (attempt >= 20) throw error;
      await new Promise((done) => setTimeout(done, 250));
    }
  }
}

interface CrashRound {
  reportedResolved: number;
  survivingWrites: number;
  watermark: string | null;
  kv: number | null;
  contiguous: boolean;
  ok: boolean;
}

async function main(): Promise<number> {
  const options = parse(process.argv.slice(2));
  const browser = findBrowser(options.browser);
  if (browser === undefined) {
    process.stderr.write('No installed Edge or Chrome found (pass --browser <exe>).\n');
    return 3;
  }
  const bundle = await build({
    entryPoints: [join(packageRoot, 'browser', 'page.ts')],
    bundle: true,
    format: 'esm',
    platform: 'browser',
    target: 'es2022',
    write: false,
    logLevel: 'warning',
  });
  const server = await startServer(bundle.outputFiles[0]?.text ?? '');
  const profile = mkdtempSync(join(tmpdir(), 'yanki-idb-'));
  const report: Record<string, unknown> = { format: 'yanki-idb-browser/1' };
  const reasons: string[] = [];
  try {
    // 1. The conformance suite.
    const suiteBrowser = launch(browser, profile, `${server.origin}/?phase=suite`);
    let suite: Posted;
    try {
      suite = await server.next('/result', () => true, 180_000);
    } finally {
      await killTree(suiteBrowser);
    }
    if (typeof suite.error === 'string') throw new Error(`the suite page failed: ${suite.error}`);
    report.engine = suite.engine;
    const results = suite.results as { name: string; ok: boolean; error?: string }[];
    const failed = results.filter((r) => !r.ok);
    report.suite = { tests: results.length, passed: results.length - failed.length, failed };
    if (results.length === 0) reasons.push('the suite ran no test');
    if (failed.length > 0) reasons.push(`${failed.length.toString()} conformance test(s) failed`);

    // 2. Crash durability: kill the browser process tree while writes are in flight, reopen.
    const rounds: CrashRound[] = [];
    for (let round = 0; round < options.crashRounds; round++) {
      const writer = launch(browser, profile, `${server.origin}/?phase=crash-write`);
      let reported = 0;
      try {
        await server.next('/progress', (b) => b.resolved === 0, 60_000);
        const enough = await server.next(
          '/progress',
          (b) => typeof b.resolved === 'number' && b.resolved >= options.crashAfter,
          120_000,
        );
        reported = enough.resolved as number;
      } finally {
        await killTree(writer);
      }
      const checker = launch(
        browser,
        profile,
        `${server.origin}/?phase=crash-check${options.tamper ? '&tamper=1' : ''}`,
      );
      let check: Posted;
      try {
        check = await server.next('/result', () => true, 60_000);
      } finally {
        await killTree(checker);
      }
      if (typeof check.error === 'string') throw new Error(`the check page failed: ${check.error}`);
      const writes = check.messages as number;
      const kv = check.kv as number | null;
      const watermark = check.watermark as string | null;
      // Calls in order: write 1, kv 1, write 2, kv 2, ... A suffix may be lost, nothing before it.
      const prefix =
        (check.contiguous as boolean) &&
        watermark === writes.toString() &&
        kv !== null &&
        (kv === writes || kv === writes - 1);
      const ok = prefix && writes >= reported && kv >= reported;
      rounds.push({
        reportedResolved: reported,
        survivingWrites: writes,
        watermark,
        kv,
        contiguous: check.contiguous as boolean,
        ok,
      });
      if (!ok)
        reasons.push(`crash round ${(round + 1).toString()}: not a prefix of the resolved calls`);
    }
    report.crash = rounds;
  } finally {
    server.close();
    await removeProfile(profile);
  }
  report.verdict = reasons.length === 0 ? 'passed' : 'failed';
  report.reasons = reasons;
  process.stdout.write(`${JSON.stringify(report, null, 2)}\n`);
  return reasons.length === 0 ? 0 : 1;
}

try {
  process.exitCode = await main();
} catch (error) {
  process.stderr.write(`${error instanceof Error ? error.message : String(error)}\n`);
  process.exitCode = 4;
}
