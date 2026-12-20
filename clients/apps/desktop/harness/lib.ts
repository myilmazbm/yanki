// Shared pieces of the scenarios: the shell process and its JSON-lines log, a second launch (the single-instance
// channel), Playwright over WebView2's DevTools port, and small checks. Everything listens on 127.0.0.1 only and
// every shell is asked to quit (never killed: a killed shell leaves its tray icon behind).
import { spawn } from 'node:child_process';
import type { ChildProcess } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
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

/** How many of the shell's last log lines a failed wait prints, and the bounds of each and of all. */
const TAIL_LINES = 25;
const TAIL_LINE_CHARS = 300;
const TAIL_VALUE_CHARS = 160;
/** A field whose name says it may carry a secret is printed as `[dropped]` (the shell writes none: belt and braces). */
const SECRET_FIELD = /token|secret|cookie|password|key|authorization/i;

/**
 * One value of a log line as a failure prints it: an address loses its query and fragment (a media token or a meeting
 * link's secret travels there), a long text is cut.
 */
function tailValue(value: unknown): unknown {
  if (typeof value === 'string') {
    const bare = value.replace(/\b([a-z][a-z0-9+.-]*:\/\/[^\s?#"]*)[?#][^\s"]*/gi, '$1?…');
    return bare.length > TAIL_VALUE_CHARS ? `${bare.slice(0, TAIL_VALUE_CHARS)}…` : bare;
  }
  if (Array.isArray(value)) return value.slice(0, 8).map(tailValue);
  if (value !== null && typeof value === 'object')
    return Object.fromEntries(
      Object.entries(value).map(([k, v]) => [k, SECRET_FIELD.test(k) ? '[dropped]' : tailValue(v)]),
    );
  return value;
}

/**
 * The shell's own last log lines since `since` (the test build's `shell.jsonl`), for a failure's message: what the shell
 * did while the harness waited. At most `TAIL_LINES` lines, each with its time after `since` and cut to
 * `TAIL_LINE_CHARS`; addresses without query or fragment, secret-looking fields dropped.
 */
export function shellTail(entries: readonly Entry[], since: number): string {
  if (entries.length === 0) return 'the shell wrote no log line since its start';
  const last = entries.slice(-TAIL_LINES);
  const lines = last.map((e) => {
    const { t, kind, ...fields } = e;
    const text = `+${String(Math.round(t - since))} ms ${kind} ${JSON.stringify(tailValue(fields))}`;
    return text.length > TAIL_LINE_CHARS ? `${text.slice(0, TAIL_LINE_CHARS)}…` : text;
  });
  const skipped = entries.length - last.length;
  return [
    `the shell's last ${String(last.length)} log lines${skipped > 0 ? ` (of ${String(entries.length)})` : ''}:`,
    ...lines.map((l) => `  ${l}`),
  ].join('\n');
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
    // 'close', not 'exit': at 'exit' stdout may still hold lines not read, and a short list reads as "none left".
    ps.on('close', () => {
      ok(text);
    });
    ps.on('error', () => {
      ok('');
    });
  });
  const needle = resolve(profile).toLowerCase();
  return out.split(/\r?\n/).filter((l) => l.toLowerCase().includes(needle)).length;
}

/** The shell's version as the build has it (`CARGO_PKG_VERSION`, the `[package]` table of src-tauri/Cargo.toml). */
export function shellVersion(): string {
  const toml = readFileSync(join(desktopRoot, 'src-tauri', 'Cargo.toml'), 'utf8');
  const version = /^\[package\][^[]*?^version\s*=\s*"([^"]+)"/m.exec(toml)?.[1];
  if (version === undefined) throw new Error('no [package] version in src-tauri/Cargo.toml');
  return version;
}

/**
 * The start the updater's relaunch makes (`update.rs`, `LaunchAfterUpdate` in the package): the hand-over's record is
 * written into `data` as the shell writes it before it hands a package to the installer (this version, the window
 * shown at the hand-over), and the switch the installer passes is returned. The shell then takes the record as
 * applied (`update.applied`), tells the page "updated" and shows its window at the first paint without asking for the
 * foreground, as after a real update.
 */
export function updaterRelaunch(data: string): string[] {
  mkdirSync(data, { recursive: true });
  const attempt = {
    version: shellVersion(),
    sha256: '0'.repeat(64),
    count: 1,
    lastAt: Date.now(),
    hidden: false,
  };
  writeFileSync(join(data, 'update-state.json'), JSON.stringify({ attempt }, null, 2));
  return ['--after-update'];
}

/**
 * The pids of the `yanki-desktop.exe` processes running now, from the query's output (`runningShellsQuery`): one
 * line per process (`<pid> <command line>`), then `count <n>`. The answer is trusted only when the query ended with
 * code 0 and its last line counts exactly the pid lines before it; anything else (PowerShell not started, the CIM
 * query failed, the output cut short) is an error, never "no shell".
 */
export function parseRunningShells(stdout: string, code: number | null): number[] {
  const lines = stdout
    .split(/\r?\n/)
    .map((l) => l.trim())
    .filter((l) => l !== '');
  const last = lines.pop();
  const count = last === undefined ? undefined : /^count (\d+)$/.exec(last)?.[1];
  const pids = lines.map((l) => Number(l.split(' ')[0]));
  if (
    code !== 0 ||
    count === undefined ||
    Number(count) !== pids.length ||
    pids.some((pid) => !Number.isInteger(pid) || pid <= 0)
  )
    throw new Failure(
      `the query for running shells failed (exit ${String(code)}, output ${JSON.stringify(stdout.slice(-200))}); nothing was started`,
    );
  return pids;
}

const runningShellsQuery =
  "$ErrorActionPreference = 'Stop'; $p = @(Get-CimInstance Win32_Process -Filter \"Name='yanki-desktop.exe'\"); foreach ($x in $p) { [string]$x.ProcessId + ' ' + $x.CommandLine }; 'count ' + $p.Count";

/** Every `yanki-desktop.exe` running now (test build or product, this run's or not), by pid. */
async function runningShells(): Promise<number[]> {
  const { stdout, stderr, code } = await new Promise<{
    stdout: string;
    stderr: string;
    code: number | null;
  }>((ok) => {
    const ps = spawn(
      'powershell.exe',
      ['-NoProfile', '-NonInteractive', '-Command', runningShellsQuery],
      { windowsHide: true },
    );
    let out = '';
    let err = '';
    ps.stdout.on('data', (d: Buffer) => (out += d.toString()));
    ps.stderr.on('data', (d: Buffer) => (err += d.toString()));
    ps.on('close', (c) => {
      ok({ stdout: out, stderr: err, code: c });
    });
    ps.on('error', (e) => {
      ok({ stdout: '', stderr: e.message, code: null });
    });
  });
  if (stderr.trim() !== '' && code !== 0)
    throw new Failure(
      `the query for running shells failed: ${stderr.trim().slice(0, 300)}; nothing was started`,
    );
  return parseRunningShells(stdout, code);
}

/** The shells `launchShell` started that have not exited yet (named as this run's in `noRunningShell`). */
const started = new Set<number>();

/**
 * Refuses a start while any `yanki-desktop.exe` runs. The single-instance channel is the application's identifier
 * (`yanki.desktop` in tauri.conf.json: a mutex and a message window in the session), not the data folder, so a start
 * made then hands its switches to the running shell, whoever started it: another run's shell, one an earlier run
 * left behind, or one of this run's that did not end. A start the running shell does not take as a test command falls
 * through to the person's show (`second_instance` in main.rs), which asks for the foreground. Called by `launchShell`
 * before each start; a failed query refuses too.
 */
export async function noRunningShell(): Promise<void> {
  const running = await runningShells();
  if (running.length > 0) {
    const ours = running.filter((pid) => started.has(pid));
    const others = running.filter((pid) => !started.has(pid));
    throw new Failure(
      `a shell is already running (${[
        ...(ours.length > 0 ? [`this run's: pid ${ours.join(', ')}`] : []),
        ...(others.length > 0 ? [`not started by this run: pid ${others.join(', ')}`] : []),
      ].join(
        '; ',
      )}): the single-instance channel is shared, so this start would be handed to it; nothing was started`,
    );
  }
}

/**
 * A desktop of the harness's own: a GitHub-hosted runner, or a run that says so (`DESKTOP_REAL_FOCUS=1`, the Desktop
 * workflow). Anywhere else the desktop is a person's, and no window of ours may appear on it.
 */
export const OWN_DESKTOP =
  process.env.DESKTOP_REAL_FOCUS === '1' ||
  (process.env.GITHUB_ACTIONS === 'true' && process.env.RUNNER_ENVIRONMENT === 'github-hosted');

/**
 * What a start is refused for before anything runs: Chromium's fake media dialog switch (it grants camera and microphone
 * without the shell's permission handler, so a run with it proves nothing; the shell drops it too, `config.rs`), and, on
 * a person's desktop, a visible start without a first-start `--test-bounds` (the shell applies it before anything can be
 * shown, and refuses every show that is not off every monitor, `--test-offscreen-only`).
 */
export function refusedStart(spec: ShellSpec): string | undefined {
  const args = spec.args ?? [];
  if (args.some((a) => a.includes('use-fake-ui-for-media-stream')))
    return 'the fake media dialog switch (--use-fake-ui-for-media-stream) bypasses the permission handler';
  if (spec.visible === true && !OWN_DESKTOP && !args.includes('--test-bounds'))
    return "a visible start on a person's desktop needs an off-screen --test-bounds at the first start (or DESKTOP_REAL_FOCUS=1 on a desktop of our own)";
  return undefined;
}

export async function launchShell(spec: ShellSpec): Promise<Shell> {
  const refused = refusedStart(spec);
  if (refused !== undefined) throw new Failure(`${spec.name}: not started: ${refused}`);
  await noRunningShell();
  mkdirSync(spec.data, { recursive: true });
  const log = join(spec.data, 'logs', 'shell.jsonl');
  const base = [
    '--test-data-dir',
    spec.data,
    ...(spec.visible === true ? [] : ['--test-hidden']),
    ...(OWN_DESKTOP ? [] : ['--test-offscreen-only']),
  ];
  const spawnedAt = Date.now();
  const child = spawn(shellExe, [...base, ...(spec.args ?? [])], {
    stdio: 'ignore',
    windowsHide: true,
  });
  const pid = child.pid;
  if (pid !== undefined) started.add(pid);
  let exited: number | null = null;
  const exit = new Promise<number>((ok) =>
    child.on('exit', (code) => {
      if (pid !== undefined) started.delete(pid);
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
      const all = entries();
      const hit = all.find((e) => e.kind === kind && predicate(e));
      if (hit) return hit;
      // The shell refused to show its window on a person's screen (`--test-offscreen-only`): the run stops here.
      const refusedShow = all.find((e) => e.kind === 'window.show-refused');
      if (refusedShow !== undefined)
        throw new Failure(
          `${spec.name}: the shell would have shown its window on screen and refused (${JSON.stringify(refusedShow)}); stopped`,
        );
      // Either failure says what the shell itself did meanwhile, so that a rare one explains itself.
      if (exited !== null)
        throw new Failure(
          `${spec.name}: shell exited (${String(exited)}) before ${kind}\n${shellTail(all, spawnedAt)}`,
        );
      if (Date.now() > deadline)
        throw new Failure(
          `${spec.name}: no ${kind} within ${String(timeoutMs)} ms (the shell still runs)\n${shellTail(all, spawnedAt)}`,
        );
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
  const shell = await launchShell(spec);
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
