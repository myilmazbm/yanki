// Playwright's global setup: starts the run's node and returns its teardown. Everything the run
// creates is recorded in the run's state file first and removed by `cleanUp`, whichever way the
// run ends (teardown, watchdog, or the next run's sweep).
import { spawn } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { cpSync, existsSync, mkdirSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import { workRoot } from './paths.ts';
import { flowSelection } from './flow-selection.ts';
import { mediaSkipReason } from './media.ts';
import {
  cleanUp,
  createRun,
  keepFailedLiveKitLog,
  killNode,
  readState,
  stopMedia,
  sweep,
  updateState,
} from './run-state.ts';
import type { RigInfo } from './rig-info.ts';
import { RIG_USERS, RUN_DIR_VARIABLE, writeRigInfo } from './rig-info.ts';
import {
  buildServer,
  createDatabase,
  createSecondDatabase,
  DATABASE,
  freePort,
  seed,
  serverPrograms,
  startNode,
} from './server.ts';
import { M3_COMMIT, oldWebBuild } from './old-build.ts';
import { keptWebBuild } from './web-build.ts';

/** Suffix of the test node's own folders in the run folder (`logs-test`, `search-test`, `node-test`). */
const TEST_NODE_FOLDERS = '-test';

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
    const state = readState(runDir);
    await killNode(state?.nodePid);
    await killNode(state?.testNodePid, 'yanki-testnode.exe');
    await stopMedia(runDir);
    // The node's log is kept with the test results (in the work root, outside the checkout) for a look
    // after a failure; it holds no token, no message body and no personal data (logging rules).
    for (const [from, to] of [
      ['logs', 'node-logs'],
      [`logs${TEST_NODE_FOLDERS}`, `node-logs${TEST_NODE_FOLDERS}`],
      ['logs-media', 'node-logs-media'],
    ] as const) {
      const logs = join(runDir, from);
      const kept = join(workRoot(), 'results', to);
      rmSync(kept, { recursive: true, force: true });
      if (existsSync(logs)) cpSync(logs, kept, { recursive: true });
    }
    try {
      const kept = keepFailedLiveKitLog(runDir, join(workRoot(), 'results', 'livekit-logs'));
      if (kept !== undefined) log(`the media server's log of this failed run: ${kept}`);
    } catch (error) {
      console.warn(`[e2e] could not keep the media server's log: ${String(error)}`);
    }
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
    let m3Web: RigInfo['m3Web'] = { error: 'not built' };
    await Promise.all([
      timed('web build', async () => {
        // Made for this checkout's source; YANKIE2E_SKIP_BUILD reuses a kept build of the same
        // source only, and the log says which source the run serves (rig/web-build.ts).
        await keptWebBuild(builtWeb, skipBuild, log);
        // The run serves a copy: a flow may change it (a lazy part missing after an upgrade).
        cpSync(builtWeb, webDir, { recursive: true });
      }),
      timed('server build', async () => {
        const programs = serverPrograms();
        if (!(skipBuild && existsSync(programs.yanki) && existsSync(programs.testNode)))
          await buildServer(log, { testNode: true });
      }),
      // The M3 build of the upgrade flow (A16): kept in the work root once built. A failure is
      // that flow's, with its reason; the other flows still run. Not made when only the media
      // flows run (rig/flow-selection.ts): A16 is not among them.
      timed('M3 web build', async () => {
        if (flowSelection() === 'media') {
          m3Web = { error: 'not built: only the media flows run (YANKIE2E_FLOWS=media)' };
          return;
        }
        try {
          m3Web = {
            dir: await oldWebBuild(M3_COMMIT, (line) => {
              log(`M3 web build: ${line}`);
            }),
          };
        } catch (error) {
          m3Web = { error: error instanceof Error ? error.message : String(error) };
          log(`M3 web build failed: ${m3Web.error}`);
        }
      }),
    ]);
    const instance = await timed('LocalDB instance and database', () =>
      createDatabase(runDir, runId),
    );
    await timed(`seed (${String(RIG_USERS)} users)`, () => seed(runDir, instance, RIG_USERS));
    const testDatabase = `${DATABASE}_files`;
    await timed('test node database and seed', async () => {
      await createSecondDatabase(runDir, instance, testDatabase);
      await seed(runDir, instance, RIG_USERS, { database: testDatabase });
    });
    const port = await freePort();
    const testPort = await freePort();
    // The test node's verdict hold: a flow creates the file to hold the fake scanner's verdicts.
    const scanHoldFile = join(runDir, 'scan-hold');
    // The shares are folders of the run (removed with it).
    mkdirSync(join(runDir, 'share'), { recursive: true });
    mkdirSync(join(runDir, 'share-test'), { recursive: true });
    await Promise.all([
      // The product node: files on a share folder of the run, scanning off (no development machine
      // proves a scanner: every file ends "not scanned", K5).
      timed('node start', () =>
        startNode({
          runDir,
          instance,
          port,
          webDir,
          settings: [
            `Yanki:Files:ShareUnc=${join(runDir, 'share')}`,
            'Yanki:Files:ScanWithAmsi=false',
          ],
        }),
      ),
      // The test node: the same composition with the fake scanner and its proof (FilePathTests' way),
      // its own database and share; a file there ends clean, or harmful when it holds the marker.
      // Its data, search index and log folders are its own too: both nodes run the search role,
      // and on one index root they would fight for the rebuild lock and serve each other's index.
      timed('test node start', () =>
        startNode({
          runDir,
          instance,
          port: testPort,
          webDir,
          program: serverPrograms().testNode,
          database: testDatabase,
          pidKey: 'testNodePid',
          folderSuffix: TEST_NODE_FOLDERS,
          settings: [
            `Yanki:Files:ShareUnc=${join(runDir, 'share-test')}`,
            'Yanki:Node:Id=e2e-test-node',
            // A media node's name and address, so this node announces calls (B23): the node holds
            // no key for it, so its health probe stops at the missing key and nothing is contacted
            // (port 1 on loopback would refuse anyway); a call placed here would answer 503.
            'Yanki:Media:Nodes:0:Name=media-1',
            'Yanki:Media:Nodes:0:Url=http://127.0.0.1:1',
          ],
          extraArguments: ['--scan-hold-file', scanHoldFile],
        }),
      ),
    ]);
    const info: RigInfo = {
      baseUrl: `http://127.0.0.1:${String(port)}`,
      runDir,
      webDir,
      instance,
      testNodeUrl: `http://127.0.0.1:${String(testPort)}`,
      scanHoldFile,
      m3Web,
    };
    writeRigInfo(info);
    process.env[RUN_DIR_VARIABLE] = runDir;
    log(`node ready at ${info.baseUrl}`);
    // The media part (rig/media.ts) starts only when a flow asks for it.
    const skip = mediaSkipReason();
    if (skip !== null) log(skip);
    if (flowSelection() === 'media') log('only the media flows run (YANKIE2E_FLOWS=media)');
  } catch (error) {
    await teardown();
    throw error;
  }
  return teardown;
}
