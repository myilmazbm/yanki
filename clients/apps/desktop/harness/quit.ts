// `--quit` (main.rs, instance.rs): with no shell running it ends at once with 0, before anything of Tauri starts; with
// a shell running it hands the command over and that shell leaves; started together with a first start, one of the two
// orders wins and nothing hangs. The case of a first instance that does not answer (code 4 at the hand-over's bound)
// is `nowebview`'s (fallback.ts).
import { spawn } from 'node:child_process';
import { existsSync, mkdirSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import {
  expect,
  Failure,
  launchShell,
  noRunningShell,
  profileProcesses,
  readLog,
  shellExe,
  waitUntil,
  withShell,
} from './lib.ts';
import type { Entry, Shell } from './lib.ts';
import type { Context } from './scenarios.ts';

/**
 * `--quit` with nothing running: from the harness's spawn to the process's exit. The process does a lock check, makes
 * its data folder and writes two log lines (16-18 ms on this machine, about 170 ms for the first start of a freshly
 * built binary, which Defender reads first). A second leaves room for a loaded runner and stays far below the 8 s at
 * which the hand-over's watchdog would end the process: a run that reached it, or Tauri's event loop, fails here.
 */
export const QUIT_ALONE_BOUND_MS = 1_000;
/** How long the harness waits for any `--quit` process before it kills it and fails (never a pass). */
const GUARD_MS = 15_000;

interface Ended {
  readonly code: number | null;
  readonly ms: number;
}

/** Starts `--quit` against `data` and waits for its end; a process still running after `GUARD_MS` fails the case. */
async function quitProcess(data: string): Promise<Ended> {
  const started = performance.now();
  const child = spawn(shellExe, ['--test-data-dir', data, '--quit'], {
    stdio: 'ignore',
    windowsHide: true,
  });
  const code = await Promise.race([
    new Promise<number | null>((ok) =>
      child.on('exit', (c) => {
        ok(c);
      }),
    ),
    sleep(GUARD_MS).then(() => 'timeout' as const),
  ]);
  const ms = Math.round(performance.now() - started);
  if (code === 'timeout') {
    child.kill();
    throw new Failure(`--quit still running after ${String(GUARD_MS)} ms (killed by the harness)`);
  }
  return { code, ms };
}

// Every data folder of this scenario is made fresh for its case, so a line is told apart by its kind and by counting,
// never by comparing the shell's time with this process's clock (see `useraddress`).
const ofKind = (entries: readonly Entry[], kind: string) => entries.filter((e) => e.kind === kind);

export async function quitScenario(ctx: Context): Promise<Record<string, unknown>> {
  const result: Record<string, unknown> = {};

  // 1. Nothing running: code 0 within the bound, its one line, no Tauri, no web view, nothing left.
  const alone: Record<string, unknown>[] = [];
  for (let i = 0; i < 3; i++) {
    const data = join(ctx.out, `qa${String(i)}`);
    rmSync(data, { recursive: true, force: true });
    mkdirSync(data, { recursive: true });
    await noRunningShell();
    const ended = await quitProcess(data);
    const entries = readLog(join(data, 'logs', 'shell.jsonl'));
    const line = ofKind(entries, 'instance.quit-none');
    expect(ended.code === 0, `--quit alone ended with ${String(ended.code)}`);
    expect(
      ended.ms < QUIT_ALONE_BOUND_MS,
      `--quit alone took ${String(ended.ms)} ms (bound ${String(QUIT_ALONE_BOUND_MS)})`,
    );
    expect(
      line.length === 1 && line[0]?.before === 'start' && line[0].lockSeen === false,
      `no instance.quit-none line from the start: ${JSON.stringify(entries)}`,
    );
    for (const kind of [
      'process.exit',
      'instance.handoff-timeout',
      'instance.quit-denied',
      'window.built',
    ])
      expect(ofKind(entries, kind).length === 0, `--quit alone wrote ${kind}`);
    const profile = join(data, 'WebView2');
    expect(
      !existsSync(profile) && (await profileProcesses(profile)) === 0,
      'a web view profile was made',
    );
    await noRunningShell();
    alone.push({ exitCode: ended.code, ms: ended.ms });
  }
  result.alone = alone;

  // 2. A shell running: the command is handed over, that shell leaves with 0, the second writes no quit-none line.
  const running = join(ctx.out, 'qr');
  rmSync(running, { recursive: true, force: true });
  result.running = await withShell(
    { name: 'q-running', data: running, args: ['--test-installed-url', 'http://127.0.0.1:9/'] },
    async (shell) => {
      await shell.waitFor('window.built', () => true, 30_000);
      const quits = () => ofKind(shell.entries(), 'instance.second').filter((e) => e.quit === true);
      const before = quits().length;
      const ended = await quitProcess(running);
      expect(ended.code === 0, `--quit to a running shell ended with ${String(ended.code)}`);
      await waitUntil('the running shell takes the quit', () => quits().length > before, 5_000);
      await waitUntil('the running shell ends', () => shell.exitCode() !== null, 15_000);
      expect(shell.exitCode() === 0, `the running shell ended with ${String(shell.exitCode())}`);
      expect(
        ofKind(shell.entries(), 'instance.quit-none').length === 0,
        'the hand-over wrote instance.quit-none',
      );
      return { secondExitCode: ended.code, secondMs: ended.ms };
    },
  );

  // 3. A first start and `--quit` together: either the quit read no lock (the start keeps running) or it handed the
  //    command over (the start leaves). Neither process hangs, and the quit's code is 0 both ways.
  const races: Record<string, unknown>[] = [];
  for (const delay of [0, 25, 100, 400]) {
    const data = join(ctx.out, `qx${String(delay)}`);
    rmSync(data, { recursive: true, force: true });
    const first: Shell = await launchShell({
      name: `q-race-${String(delay)}`,
      data,
      args: ['--test-installed-url', 'http://127.0.0.1:9/'],
    });
    try {
      await sleep(delay);
      const ended = await quitProcess(data);
      expect(
        ended.code === 0,
        `--quit ${String(delay)} ms after a start ended with ${String(ended.code)}`,
      );
      // Only the quit process writes this kind, and the folder is fresh: any such line is this quit's.
      const none = ofKind(first.entries(), 'instance.quit-none').length > 0;
      if (none) {
        // The quit came first: the start is not touched.
        await first.waitFor('window.built', () => true, 30_000);
        expect(first.exitCode() === null, 'the start ended although the quit found nothing');
      } else {
        await waitUntil('the started shell ends', () => first.exitCode() !== null, 15_000);
        expect(first.exitCode() === 0, `the started shell ended with ${String(first.exitCode())}`);
      }
      races.push({ delayMs: delay, quitMs: ended.ms, order: none ? 'quit-first' : 'handed-over' });
    } finally {
      await first.quit();
    }
  }
  result.races = races;
  if (!existsSync(join(running, 'logs'))) throw new Failure('no log of the running shell');
  return result;
}
