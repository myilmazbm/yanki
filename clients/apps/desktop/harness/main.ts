// Runs scenarios against the shell's test build (src-tauri/target/test-run/release) and one real node for the whole run:
//   DESKTOP_OUT=<scratch folder> node harness/main.ts <scenario> [...]
// on processors 0-23 (cmd /c start /b /wait /affinity FFFFFF ...). Each scenario writes
// <DESKTOP_OUT>/results/<scenario>.json; every shell is asked to quit, the node is stopped and its LocalDB instance
// and folders are removed. The web end-to-end rig's work folder (YANKIE2E_WORK) defaults to <DESKTOP_OUT>/e2e-work.
// A run that names a product flow or the cut flow (flows.ts, cut.ts) gets the test node (rig.ts) for all its scenarios;
// a run that names only scenarios without a node (the media scenarios, media.ts) starts none; a run that names a call
// scenario (call.ts) gets the node with real media (callrig.ts) once, or skips those scenarios with one line when
// YANKIE2E_LIVEKIT is not set. A watchdog (watchdog.ts) cleans up after a harness that is killed.
import './ts-resolve.ts';
import { spawn } from 'node:child_process';
import { existsSync, mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { dir, outRoot, shellExe } from './lib.ts';
import { outTooGeneral } from './outfolder.ts';
import type { Rig } from './rig.ts';
import type { CallRig } from './callrig.ts';

const out = outRoot();
// The watchdog stops processes by this folder in their command line (outfolder.ts): never by a general one.
const general = outTooGeneral(out);
if (general !== null)
  throw new Error(
    `DESKTOP_OUT is too general for the watchdog (${general}): give a folder of the run's own`,
  );

/** The rig of a run without a node: any use is a fault of the scenario's set (NO_NODE). */
function noRig(): Rig {
  return new Proxy({} as Rig, {
    get() {
      throw new Error('this run started no node (NO_NODE): the scenario must not use the rig');
    },
  });
}
process.env.YANKIE2E_WORK ??= join(out, 'e2e-work');
const { scenarios, NO_SHELL, NO_NODE, TEST_NODE, CALL_NODE } = await import('./scenarios.ts');
const { startRig } = await import('./rig.ts');
const { callSkipReason, startCallRig } = await import('./callrig.ts');

const names = process.argv.slice(2);
if (names.length === 0 || names.some((n) => !(n in scenarios))) {
  console.info(`scenarios: ${Object.keys(scenarios).join(', ')}`);
  process.exit(2);
}
// `updatereal` starts the installed product build and `cut-web` a browser, not the test build.
if (names.some((n) => !NO_SHELL.has(n)) && !existsSync(shellExe))
  throw new Error(
    'build the shell first: cargo build --release --features test-run --target-dir target/test-run in src-tauri',
  );
mkdirSync(join(out, 'results'), { recursive: true });
const log = (line: string) => {
  console.info(line);
};
// A harness killed half way leaves no shell, browser, node or media server behind (watchdog.ts); ended here when the
// harness ends on its own.
const watchdog = spawn(
  process.execPath,
  [join(import.meta.dirname, 'watchdog.ts'), String(process.pid), out],
  {
    detached: true,
    stdio: 'ignore',
    windowsHide: true,
    env: { ...process.env, DESKTOP_SHELL_EXE_RESOLVED: shellExe },
  },
);
watchdog.unref();
const needsNode = names.some((n) => !NO_NODE.has(n));
const callNames = names.filter((n) => CALL_NODE.has(n));
const callSkip = callNames.length > 0 ? callSkipReason() : null;
if (callSkip !== null) log(`[call] skipped: ${callSkip}`);
let rig: Rig | null = null;
let callRig: CallRig | null = null;
let callError: Error | null = null;
let failed = 0;
try {
  rig = needsNode
    ? await startRig(log, { node: names.some((n) => TEST_NODE.has(n)) ? 'test' : 'product' })
    : null;
  if (callNames.length > 0 && callSkip === null) {
    try {
      callRig = await startCallRig(log);
    } catch (error) {
      // Every call scenario of the run fails with the reason; the others run.
      callError =
        error instanceof Error ? error : new Error('the node with real media could not start');
    }
  }
  for (const name of names) {
    const scenario = scenarios[name];
    if (scenario === undefined) continue;
    const started = Date.now();
    const result: Record<string, unknown> = {
      scenario: name,
      started: new Date(started).toISOString(),
      node: CALL_NODE.has(name) ? 'media' : (rig?.node ?? 'none'),
      nodeRuntime: rig?.nodeRuntime ?? null,
    };
    try {
      if (CALL_NODE.has(name) && callSkip !== null) {
        result.skipped = callSkip;
      } else {
        if (CALL_NODE.has(name) && callError !== null) throw callError;
        Object.assign(
          result,
          await scenario({
            rig: rig ?? noRig(),
            call: callRig,
            out: dir(name),
            log: (l) => {
              log(`[${name}] ${l}`);
            },
          }),
        );
      }
      result.ok = true;
    } catch (error) {
      failed++;
      result.ok = false;
      result.error = error instanceof Error ? (error.stack ?? error.message) : String(error);
      console.error(`[${name}] FAILED ${String(result.error)}`);
    }
    result.seconds = (Date.now() - started) / 1000;
    writeFileSync(join(out, 'results', `${name}.json`), JSON.stringify(result, null, 2));
    // A scenario that pins a known defect (call.ts, P48) passes while the defect shows, and says so.
    const known = (result.knownDefect as { id?: string } | undefined)?.id;
    log(
      `[${name}] ${result.ok === true ? (result.skipped === undefined ? (known === undefined ? 'passed' : `passed (known defect pinned: ${known})`) : 'skipped') : 'failed'} in ${(result.seconds as number).toFixed(1)} s`,
    );
  }
} finally {
  await callRig?.stop();
  await rig?.stop();
  if (watchdog.pid !== undefined) {
    try {
      process.kill(watchdog.pid);
    } catch {
      // Already gone.
    }
  }
}
process.exit(failed > 0 ? 1 : 0);
