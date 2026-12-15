// What one run created, and the one clean-up every exit path uses (the run's teardown, the
// watchdog when the runner dies, the sweep at the start of the next run). The state file is
// written before each thing is created, so a run that stops half way is still cleaned up whole:
// its node process, its LocalDB instance with its database, and its folder.
import { spawn } from 'node:child_process';
import {
  existsSync,
  mkdirSync,
  readdirSync,
  readFileSync,
  renameSync,
  rmSync,
  statSync,
  writeFileSync,
} from 'node:fs';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { workRoot } from './paths.ts';

export interface RunState {
  readonly runId: string;
  /** The process that owns the run (the test runner). */
  readonly owner: number;
  /** The process that cleans up if the owner dies first. */
  readonly watchdog?: number;
  /** A LocalDB instance this run created (and only then). */
  readonly instance?: string;
  /** The node process, while it runs. */
  readonly nodePid?: number;
  /** The file flows' test node (`yanki-testnode.exe`), while it runs. */
  readonly testNodePid?: number;
  /**
   * The media part was started (rig/media.ts): written before any of it is created, so every exit
   * path stops LiveKit and the media node (`stopMedia`).
   */
  readonly media?: boolean;
  /** LiveKit (`livekit-server.exe`), while it runs. */
  readonly liveKitPid?: number;
  /** The node with real media (`yanki.exe`), while it runs. */
  readonly mediaNodePid?: number;
  /** The teardown finished; nothing is left to do. */
  readonly done?: boolean;
}

const STATE = 'state.json';
/** Run folders are named `r<time><pid>`; nothing else in the work root is touched. */
const RUN_NAME = /^r[0-9a-z]+-\d+$/;

export function runsRoot(): string {
  return join(workRoot(), 'runs');
}

export function readState(runDir: string): RunState | null {
  try {
    return JSON.parse(readFileSync(join(runDir, STATE), 'utf8')) as RunState;
  } catch {
    return null;
  }
}

/** Merges `patch` into the state file (write and rename: a reader never sees half a file). */
export function updateState(runDir: string, patch: Partial<RunState>): RunState {
  const next = { ...readState(runDir), ...patch } as RunState;
  const temporary = join(runDir, `${STATE}.tmp`);
  writeFileSync(temporary, JSON.stringify(next, null, 2));
  replaceFile(temporary, join(runDir, STATE));
  return next;
}

/**
 * Renames `from` over `to`. Windows refuses (EPERM, EBUSY, EACCES) while another process (the
 * watchdog, a virus scanner) has `to` open for a moment; tried again for up to 2 s.
 */
function replaceFile(from: string, to: string): void {
  const pause = new Int32Array(new SharedArrayBuffer(4));
  for (let attempt = 1; ; attempt += 1) {
    try {
      renameSync(from, to);
      return;
    } catch (error) {
      const code = (error as NodeJS.ErrnoException).code;
      if (attempt >= 40 || (code !== 'EPERM' && code !== 'EBUSY' && code !== 'EACCES')) throw error;
      Atomics.wait(pause, 0, 0, 50);
    }
  }
}

/** A new run folder with its state file, owned by this process. */
export function createRun(): { runId: string; runDir: string } {
  const runId = `r${Date.now().toString(36)}-${String(process.pid)}`;
  const runDir = join(runsRoot(), runId);
  mkdirSync(runDir, { recursive: true });
  updateState(runDir, { runId, owner: process.pid });
  return { runId, runDir };
}

export function isAlive(pid: number | undefined): boolean {
  if (pid === undefined || pid <= 0) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch (error) {
    return (error as NodeJS.ErrnoException).code === 'EPERM';
  }
}

export interface CommandResult {
  readonly code: number;
  readonly output: string;
}

/** Runs a program without a shell and collects its output (both streams). */
export function run(
  file: string,
  args: readonly string[],
  options: { env?: NodeJS.ProcessEnv; timeoutMs?: number; cwd?: string } = {},
): Promise<CommandResult> {
  return new Promise((resolve, reject) => {
    const child = spawn(file, args, {
      env: options.env ?? process.env,
      cwd: options.cwd,
      windowsHide: true,
      stdio: ['ignore', 'pipe', 'pipe'],
    });
    let output = '';
    child.stdout.on('data', (chunk: Buffer) => (output += chunk.toString()));
    child.stderr.on('data', (chunk: Buffer) => (output += chunk.toString()));
    const timer =
      options.timeoutMs === undefined
        ? undefined
        : setTimeout(() => {
            child.kill();
          }, options.timeoutMs);
    child.on('error', (error) => {
      clearTimeout(timer);
      reject(error);
    });
    child.on('exit', (code) => {
      clearTimeout(timer);
      resolve({ code: code ?? -1, output });
    });
  });
}

/** Whether `pid` is a running `image` (a reused pid of another program is left alone). */
async function isImage(pid: number, image: string): Promise<boolean> {
  if (!isAlive(pid)) return false;
  const { output } = await run('tasklist', ['/FI', `PID eq ${String(pid)}`, '/FO', 'CSV', '/NH']);
  return output.toLowerCase().includes(`"${image.toLowerCase()}"`);
}

export async function killNode(pid: number | undefined, image = 'yanki.exe'): Promise<void> {
  if (pid === undefined || !(await isImage(pid, image))) return;
  await run('taskkill', ['/PID', String(pid), '/T', '/F']);
  for (let i = 0; i < 50 && isAlive(pid); i += 1) await sleep(100);
}

/** LiveKit's folder in the run folder (its configuration and log; rig/media.ts). */
export const MEDIA_LIVEKIT_FOLDER = 'livekit';
/** The media node's data folder in the run folder (`node` + its folder suffix; rig/media.ts). */
export const MEDIA_NODE_FOLDER = 'node-media';

/**
 * Stops whatever of the media part runs: by the process ids in the state, then every
 * `livekit-server.exe` and `yanki.exe` whose command line carries the run's folder (a process
 * started just before its id was recorded). Safe to call more than once, from any process.
 */
export async function stopMedia(runDir: string): Promise<void> {
  const state = readState(runDir);
  if (state?.media !== true) return;
  // The recorded ones first (a reused id of another program is left alone), the media node
  // before LiveKit so the node's log ends cleanly.
  await killNode(state.mediaNodePid);
  await killNode(state.liveKitPid, 'livekit-server.exe');
  const pids = new Set<number>();
  // Win32_Process gives the command line; the folder is handed over in the environment, not
  // spliced into the script.
  const { output } = await run(
    'powershell.exe',
    [
      '-NoProfile',
      '-NonInteractive',
      '-Command',
      "Get-CimInstance Win32_Process -Filter \"Name='livekit-server.exe' OR Name='yanki.exe'\" | " +
        'Where-Object { $_.CommandLine -and ($_.CommandLine.Contains($env:YANKIE2E_STOP_LIVEKIT) -or ' +
        '$_.CommandLine.Contains($env:YANKIE2E_STOP_NODE)) } | ForEach-Object { $_.ProcessId }',
    ],
    {
      env: {
        ...process.env,
        // LiveKit's configuration and the media node's data folder are in these (rig/media.ts);
        // the run's other nodes carry neither.
        YANKIE2E_STOP_LIVEKIT: join(runDir, MEDIA_LIVEKIT_FOLDER),
        YANKIE2E_STOP_NODE: join(runDir, MEDIA_NODE_FOLDER),
      },
      timeoutMs: 60_000,
    },
  );
  for (const line of output.split(/\r?\n/)) {
    const pid = Number(line.trim());
    if (Number.isInteger(pid) && pid > 0) pids.add(pid);
  }
  for (const pid of pids) {
    if (pid === process.pid || !isAlive(pid)) continue;
    await run('taskkill', ['/PID', String(pid), '/T', '/F']);
    for (let i = 0; i < 50 && isAlive(pid); i += 1) await sleep(100);
  }
}

export async function localDbInstances(): Promise<string[]> {
  const { output } = await run('sqllocaldb', ['info']);
  return output
    .split(/\r?\n/)
    .map((line) => line.trim())
    .filter((line) => line !== '');
}

export async function deleteInstance(instance: string): Promise<void> {
  if ((await localDbInstances()).includes(instance)) {
    await run('sqllocaldb', ['stop', instance, '-k'], { timeoutMs: 60_000 });
    await run('sqllocaldb', ['delete', instance], { timeoutMs: 60_000 });
  }
  // `sqllocaldb delete` leaves the instance's own folder (error logs) behind; it was this run's.
  const folder = join(
    process.env.LOCALAPPDATA ?? '',
    'Microsoft',
    'Microsoft SQL Server Local DB',
    'Instances',
    instance,
  );
  if (process.env.LOCALAPPDATA !== undefined && existsSync(folder)) {
    rmSync(folder, { recursive: true, force: true });
  }
}

async function removeFolder(dir: string): Promise<boolean> {
  for (let attempt = 0; attempt < 20; attempt += 1) {
    try {
      rmSync(dir, { recursive: true, force: true });
      return true;
    } catch {
      // A file still held by a process that is exiting (the node's log, the database files).
      await sleep(500);
    }
  }
  return !existsSync(dir);
}

/**
 * Removes everything the run created: the node processes (and the media part's), the LocalDB instance (its database files
 * live in the run folder) and the run folder. Safe to call more than once and from any process.
 * Returns what could not be removed.
 */
export async function cleanUp(runDir: string): Promise<string[]> {
  const state = readState(runDir);
  const left: string[] = [];
  if (state !== null) {
    await killNode(state.nodePid);
    await killNode(state.testNodePid, 'yanki-testnode.exe');
    await stopMedia(runDir);
    for (const pid of [state.nodePid, state.testNodePid, state.liveKitPid, state.mediaNodePid])
      if (pid !== undefined && isAlive(pid)) left.push(`process ${String(pid)}`);
    if (state.instance !== undefined) {
      try {
        await deleteInstance(state.instance);
      } catch {
        // Reported below.
      }
      if ((await localDbInstances()).includes(state.instance))
        left.push(`LocalDB instance ${state.instance}`);
    }
    if (left.length === 0) updateState(runDir, { done: true });
  }
  if (left.length === 0 && !(await removeFolder(runDir))) left.push(`folder ${runDir}`);
  return left;
}

/**
 * Cleans up runs whose owner and watchdog are both gone (a runner killed together with its
 * watchdog, a reboot). A run of a living runner is never touched.
 */
export async function sweep(): Promise<void> {
  const root = runsRoot();
  if (!existsSync(root)) return;
  for (const name of readdirSync(root)) {
    if (!RUN_NAME.test(name)) continue;
    const dir = join(root, name);
    const state = readState(dir);
    if (state === null) {
      // A folder whose state was never written: stale after ten minutes.
      if (Date.now() - statSync(dir).mtimeMs > 10 * 60_000) await removeFolder(dir);
      continue;
    }
    if (isAlive(state.owner) || isAlive(state.watchdog)) continue;
    const left = await cleanUp(dir);
    if (left.length > 0) console.warn(`[e2e] an earlier run left ${left.join(', ')}`);
  }
}
