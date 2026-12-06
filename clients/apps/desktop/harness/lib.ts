// Shared pieces of the scenarios: the shell process and its JSON-lines log, a second launch (the single-instance
// channel), Playwright over WebView2's DevTools port, and small checks. Everything listens on 127.0.0.1 only and
// every shell is asked to quit (never killed: a killed shell leaves its tray icon behind).
import { spawn } from 'node:child_process';
import type { ChildProcess } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { chromium } from 'playwright-core';
import type { Browser, BrowserContext, Page } from 'playwright-core';

export const desktopRoot = resolve(import.meta.dirname, '..');
/**
 * The test build (cargo feature `test-run`, its own target folder): the shipped build has no `--test-*` switch.
 * `DESKTOP_SHELL_EXE` names another test build (an earlier commit's, to show that a flow fails without a change).
 */
export const shellExe =
  process.env.DESKTOP_SHELL_EXE ??
  join(desktopRoot, 'src-tauri', 'target', 'test-run', 'release', 'yanki-desktop.exe');

/** The scenarios' output folder (logs, profiles, downloads): `DESKTOP_OUT`, outside the checkout. */
export function outRoot(): string {
  const out = process.env.DESKTOP_OUT;
  if (out === undefined || out === '') throw new Error('DESKTOP_OUT is not set');
  mkdirSync(out, { recursive: true });
  return resolve(out);
}

export function dir(...parts: string[]): string {
  const path = join(outRoot(), ...parts);
  mkdirSync(path, { recursive: true });
  return path;
}

export class Failure extends Error {}

export function expect(condition: unknown, message: string): asserts condition {
  if (!condition) throw new Failure(message);
}

export type Entry = Record<string, unknown> & { readonly kind: string; readonly t: number };

export function readLog(path: string): Entry[] {
  if (!existsSync(path)) return [];
  return readFileSync(path, 'utf8')
    .split('\n')
    .filter((line) => line.trim().startsWith('{'))
    .map((line) => JSON.parse(line) as Entry);
}

export interface ShellSpec {
  readonly name: string;
  /** The shell's data folder (`--test-data-dir`): profile, settings, logs. */
  readonly data: string;
  readonly args?: readonly string[];
  /** Leave out `--test-hidden` (a short visible run). */
  readonly visible?: boolean;
}

export interface Shell {
  readonly name: string;
  readonly data: string;
  readonly child: ChildProcess;
  readonly spawnedAt: number;
  entries(): Entry[];
  waitFor(kind: string, predicate?: (e: Entry) => boolean, timeoutMs?: number): Promise<Entry>;
  second(extra: readonly string[], timeoutMs?: number): Promise<number | 'timeout'>;
  quit(): Promise<void>;
  /** The exit code once the shell process ended on its own or was asked to, else `null`. */
  exitCode(): number | null;
}

/** How many WebView2 processes still use `profile` as their user data folder. */
export async function profileProcesses(profile: string): Promise<number> {
  const script =
    'Get-CimInstance Win32_Process -Filter "Name=\'msedgewebview2.exe\'" | Select-Object -ExpandProperty CommandLine';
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
  const needle = resolve(profile).toLowerCase();
  return out.split(/\r?\n/).filter((l) => l.toLowerCase().includes(needle)).length;
}

export function launchShell(spec: ShellSpec): Shell {
  mkdirSync(spec.data, { recursive: true });
  const log = join(spec.data, 'logs', 'shell.jsonl');
  const base = ['--test-data-dir', spec.data, ...(spec.visible === true ? [] : ['--test-hidden'])];
  const spawnedAt = Date.now();
  const child = spawn(shellExe, [...base, ...(spec.args ?? [])], {
    stdio: 'ignore',
    windowsHide: true,
  });
  let exited: number | null = null;
  const exit = new Promise<number>((ok) =>
    child.on('exit', (code) => {
      exited = code ?? -1;
      ok(exited);
    }),
  );
  const entries = (): Entry[] => readLog(log).filter((e) => e.t >= spawnedAt - 5);
  const waitFor = async (
    kind: string,
    predicate: (e: Entry) => boolean = () => true,
    timeoutMs = 30_000,
  ): Promise<Entry> => {
    const deadline = Date.now() + timeoutMs;
    for (;;) {
      const hit = entries().find((e) => e.kind === kind && predicate(e));
      if (hit) return hit;
      if (exited !== null)
        throw new Failure(`${spec.name}: shell exited (${String(exited)}) before ${kind}`);
      if (Date.now() > deadline)
        throw new Failure(`${spec.name}: no ${kind} within ${String(timeoutMs)} ms`);
      await sleep(50);
    }
  };
  const second = async (
    extra: readonly string[],
    timeoutMs = 15_000,
  ): Promise<number | 'timeout'> => {
    const other = spawn(shellExe, ['--test-data-dir', spec.data, ...extra], {
      stdio: 'ignore',
      windowsHide: true,
    });
    const code = await Promise.race([
      new Promise<number>((ok) =>
        other.on('exit', (c) => {
          ok(c ?? -1);
        }),
      ),
      sleep(timeoutMs).then(() => 'timeout' as const),
    ]);
    if (code === 'timeout') other.kill();
    return code;
  };
  const quit = async (): Promise<void> => {
    if (exited === null) {
      await second(['--quit']);
      const code = await Promise.race([exit, sleep(20_000).then(() => 'timeout' as const)]);
      if (code === 'timeout') {
        // Last resort only.
        child.kill();
        throw new Failure(`${spec.name}: shell did not exit after --quit`);
      }
    }
    // WebView2's browser process outlives the host for a moment while it writes the profile.
    const profile = join(spec.data, 'WebView2');
    const quitAt = Date.now();
    while (Date.now() - quitAt < 20_000 && (await profileProcesses(profile)) > 0) await sleep(200);
  };
  return {
    name: spec.name,
    data: spec.data,
    child,
    spawnedAt,
    entries,
    waitFor,
    second,
    quit,
    exitCode: () => exited,
  };
}

/** Runs `body` with a shell and always asks it to quit. */
export async function withShell<T>(
  spec: ShellSpec,
  body: (shell: Shell) => Promise<T>,
): Promise<T> {
  const shell = launchShell(spec);
  try {
    return await body(shell);
  } finally {
    await shell.quit();
  }
}

export interface Attached {
  readonly browser: Browser;
  readonly context: BrowserContext;
  readonly page: Page;
}

/** Playwright over WebView2's DevTools port (127.0.0.1); the page whose url starts with `prefix`. */
export async function attach(port: number, prefix: string, timeoutMs = 30_000): Promise<Attached> {
  const deadline = Date.now() + timeoutMs;
  let browser: Browser | undefined;
  while (browser === undefined) {
    try {
      browser = await chromium.connectOverCDP(`http://127.0.0.1:${String(port)}`, {
        timeout: 5_000,
      });
    } catch (error) {
      if (Date.now() > deadline) throw error;
      await sleep(200);
    }
  }
  for (;;) {
    const pages = browser.contexts().flatMap((c) => c.pages());
    const page = pages.find((p) => p.url().startsWith(prefix));
    if (page) {
      // Playwright takes the browser's downloads over on connecting; the shell must see them (spike, 5).
      const cdp = await browser.newBrowserCDPSession();
      await cdp.send('Browser.setDownloadBehavior', { behavior: 'default' });
      return { browser, context: page.context(), page };
    }
    if (Date.now() > deadline)
      throw new Failure(`no page at ${prefix}: ${pages.map((p) => p.url()).join(', ')}`);
    await sleep(200);
  }
}

export interface InvokeResult {
  readonly ok: boolean;
  readonly value?: unknown;
  readonly error?: string;
}

/** A bridge command from page script, as the web module calls it. */
export function invoke(
  page: Page,
  cmd: string,
  args: Record<string, unknown> = {},
): Promise<InvokeResult> {
  return page.evaluate(
    async ([c, a]) => {
      const internals = (
        window as unknown as {
          __TAURI_INTERNALS__?: { invoke(c: string, a: unknown): Promise<unknown> };
        }
      ).__TAURI_INTERNALS__;
      if (internals === undefined) return { ok: false, error: 'no __TAURI_INTERNALS__' };
      try {
        return { ok: true, value: await internals.invoke(c, a) };
      } catch (e) {
        return { ok: false, error: String(e) };
      }
    },
    [cmd, args] as const,
  );
}

export async function waitUntil(
  what: string,
  check: () => boolean | Promise<boolean>,
  timeoutMs = 30_000,
) {
  const deadline = Date.now() + timeoutMs;
  while (!(await check())) {
    if (Date.now() > deadline) throw new Failure(`not within ${String(timeoutMs)} ms: ${what}`);
    await sleep(100);
  }
}

export function median(values: readonly number[]): number {
  const sorted = [...values].sort((a, b) => a - b);
  return sorted[Math.floor(sorted.length / 2)] ?? Number.NaN;
}
