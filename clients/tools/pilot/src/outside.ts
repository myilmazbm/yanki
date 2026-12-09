// Commands that create, start, stop or delete the LocalDB instance run where the supervisor runs:
// in a process WMI (or, for an elevated caller, the desktop shell with an ordinary token) starts.
// A shell inside a packaged application (the Claude app) sees a private copy of the user's
// registry, in which `sqllocaldb` keeps its instances; an instance made there does not exist for
// the supervisor (seen on 2026-12-01). Started this way, every command sees the user's own
// registry, whoever runs it; its output comes back through a log file.
import { appendFileSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { isAlive } from '../../../apps/web/e2e/rig/run-state.ts';
import { startDetached } from './machine.ts';

/** Runs `script argv... --work <work> --outside-log <log>` outside; returns its exit code. */
export async function runOutside(
  script: string,
  argv: readonly string[],
  work: string,
  allowElevated: boolean,
): Promise<number> {
  // Outside the work folder: `remove` deletes that folder.
  const log = join(
    tmpdir(),
    `yanki-pilot-command-${String(Date.now())}-${String(process.pid)}.log`,
  );
  writeFileSync(log, '');
  // Not in the work folder either: a process's current folder cannot be deleted.
  let pid: number;
  try {
    ({ pid } = await startDetached(
      process.execPath,
      [script, ...argv, '--work', work, '--outside-log', log],
      tmpdir(),
      allowElevated,
    ));
  } catch (error) {
    rmSync(log, { force: true });
    throw error;
  }
  let shown = 0;
  const show = () => {
    const text = readFileSync(log, 'utf8');
    const fresh = text.slice(shown);
    shown = text.length;
    const lines = fresh.split('\n').filter((line) => !line.startsWith('#exit '));
    if (lines.join('').trim() !== '') process.stdout.write(lines.join('\n'));
    return /#exit (-?\d+)\s*$/.exec(text);
  };
  for (;;) {
    await sleep(500);
    const ended = show();
    if (ended?.[1] !== undefined) {
      rmSync(log, { force: true });
      return Number(ended[1]);
    }
    if (!isAlive(pid)) {
      await sleep(500);
      const late = show();
      if (late?.[1] !== undefined) {
        rmSync(log, { force: true });
        return Number(late[1]);
      }
      console.error(`the command ended without an exit code; its output is in ${log}`);
      return 1;
    }
  }
}

/** In the process started outside: what it says goes to the caller's log. */
export function writeToOutsideLog(log: string): void {
  const write = (...parts: unknown[]) => {
    appendFileSync(log, `${parts.map(String).join(' ')}\n`);
  };
  console.log = write;
  console.error = write;
}

/** In the process started outside: tells the caller how it ended (call once, at the very end). */
export function endOutsideLog(argv: readonly string[]): void {
  const at = argv.indexOf('--outside-log');
  const log = at > 0 ? argv[at + 1] : undefined;
  if (log !== undefined)
    appendFileSync(log, `#exit ${String(Number(process.exitCode ?? 0) || 0)}\n`);
}
