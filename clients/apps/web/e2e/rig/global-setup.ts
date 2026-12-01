// Playwright's global setup: starts the run's node and returns its teardown. Everything the run
// creates is recorded in the run's state file first and removed by `cleanUp`, whichever way the
// run ends (teardown, watchdog, or the next run's sweep).
import { spawn } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { cpSync, existsSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import { workRoot } from './paths.ts';
import { cleanUp, createRun, killNode, readState, sweep, updateState } from './run-state.ts';
import type { RigInfo } from './rig-info.ts';
import { RIG_USERS, RUN_DIR_VARIABLE, writeRigInfo } from './rig-info.ts';
import {
  buildServer,
  createDatabase,
  freePort,
  seed,
  serverPrograms,
  startNode,
} from './server.ts';
import { buildWeb } from './web-build.ts';

const log = (line: string) => {
  console.info(`[e2e] ${line}`);
};

async function timed<T>(what: string, step: () => Promise<T>): Promise<T> {
  const started = performance.now();
  const result = await step();
  log(`${what}: ${((performance.now() - started) / 1000).toFixed(1)} s`);
  return result;
}

export default async function globalSetup(): Promise<() => Promise<void>> {
  await sweep();
  const { runId, runDir } = createRun();
  const watchdog = spawn(
    process.execPath,
    [join(import.meta.dirname, 'watchdog.ts'), runDir, String(process.pid)],
    { detached: true, stdio: 'ignore', windowsHide: true },
  );
  watchdog.unref();
  updateState(runDir, { ...(watchdog.pid === undefined ? {} : { watchdog: watchdog.pid }) });

  const teardown = async () => {
    const node = readState(runDir)?.nodePid;
    await killNode(node);
    // The node's log is kept with the test results (the worktree's ignored folder) for a look
    // after a failure; it holds no token, no message body and no personal data (logging rules).
    const logs = join(runDir, 'logs');
    const kept = join(import.meta.dirname, '..', '.results', 'node-logs');
    rmSync(kept, { recursive: true, force: true });
    if (existsSync(logs)) cpSync(logs, kept, { recursive: true });
    const left = await cleanUp(runDir);
    if (left.length > 0) console.warn(`[e2e] could not remove ${left.join(', ')}`);
  };

  try {
    // The run secret the seeded sessions derive from: in this process and its children (the seed
    // tool, the test workers), never in the node's environment, never printed or written.
    process.env.YANKILOAD_RUN_SECRET = randomBytes(36).toString('base64');
    const skipBuild = process.env.YANKIE2E_SKIP_BUILD === '1';
    const builtWeb = join(workRoot(), 'build', 'web');
    const webDir = join(runDir, 'web');
    await Promise.all([
      timed('web build', async () => {
        if (!(skipBuild && existsSync(join(builtWeb, 'index.html'))))
          await buildWeb({ outDir: builtWeb });
        // The run serves a copy: a flow may change it (a lazy part missing after an upgrade).
        cpSync(builtWeb, webDir, { recursive: true });
      }),
      timed('server build', async () => {
        if (!(skipBuild && existsSync(serverPrograms().yanki))) await buildServer(log);
      }),
    ]);
    const instance = await timed('LocalDB instance and database', () =>
      createDatabase(runDir, runId),
    );
    await timed(`seed (${String(RIG_USERS)} users)`, () => seed(runDir, instance, RIG_USERS));
    const port = await freePort();
    await timed('node start', () => startNode({ runDir, instance, port, webDir }));
    const info: RigInfo = { baseUrl: `http://127.0.0.1:${String(port)}`, runDir, webDir, instance };
    writeRigInfo(info);
    process.env[RUN_DIR_VARIABLE] = runDir;
    log(`node ready at ${info.baseUrl}`);
  } catch (error) {
    await teardown();
    throw error;
  }
  return teardown;
}
