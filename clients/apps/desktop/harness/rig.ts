// A node for the scenarios, built on the web end-to-end rig (clients/apps/web/e2e/rig): its own LocalDB instance and
// database in the run folder, seeded users with sessions and direct conversations with messages, the production
// build of the web application (this checkout's, with the desktop module), the production environment and policy,
// loopback only, Windows sign-in (Negotiate) off: nothing in the window is ever challenged for the machine user's
// identity. Its PublicUrl is the front's origin (servers.ts). Everything is removed by `stop()`.
//
// The node is the product's `yanki.exe`, or (`node: 'test'`, the product flows and the cut flow) the web flows' test
// node (`yanki-testnode.exe`, server/tools/Yanki.TestNode): the product's own entry point with a fake scanner, so a file
// ends "clean" (or "harmful" when it holds the marker) where the antivirus test string is never created. Its file
// share is a folder of the run.
import { randomBytes } from 'node:crypto';
import { closeSync, cpSync, existsSync, mkdirSync, openSync } from 'node:fs';
import { spawn } from 'node:child_process';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import * as rigInfo from '../../web/e2e/rig/rig-info.ts';
import * as runState from '../../web/e2e/rig/run-state.ts';
import * as server from '../../web/e2e/rig/server.ts';
import * as webBuild from '../../web/e2e/rig/web-build.ts';
import { workRoot } from '../../web/e2e/rig/paths.ts';
import { readNodeRuntime } from './noderuntime.ts';
import type { NodeRuntime } from './noderuntime.ts';
import { startFront } from './servers.ts';
import type { Front } from './servers.ts';

export const SESSION_COOKIE = rigInfo.SESSION_COOKIE;
// 0-5 the shell's scenarios, 1 and 6-19 the product flows and the cut flow (flows.ts, cut.ts), 18-25 presence.ts.
export const USERS = 26;
/** What `startRig` seeds, as a run's conditions name it (the `yanki-seed run` arguments below). */
export const SEED_TEXT =
  '26 seeded users, 6-8 direct conversations each, 3000 messages in all, no groups or channels (yanki-seed, seed 1)';
export const SESSION_HOURS = 12;

export interface RigOptions {
  /** `test`: the test node with a share folder and its fake scanner (files end clean). Default `product`. */
  readonly node?: 'product' | 'test';
}

export interface Rig {
  readonly runDir: string;
  readonly node: 'product' | 'test';
  /** The node program this rig started and how it runs (read once it was ready; noderuntime.ts). */
  readonly nodeRuntime: NodeRuntime;
  /** The node's file share (a folder of the run; files work on the test node only). */
  readonly share: string;
  readonly nodeUrl: string;
  readonly front: Front;
  token(ordinal: number): string;
  api(ordinal: number, path: string): Promise<{ status: number; body: unknown }>;
  /** `yanki <args>` against the node's database (the update commands), with `--set` values added. */
  cli(args: readonly string[], settings?: readonly string[]): Promise<runState.CommandResult>;
  stop(): Promise<string[]>;
}

export async function startRig(
  log: (line: string) => void,
  options: RigOptions = {},
): Promise<Rig> {
  const node = options.node ?? 'product';
  await runState.sweep();
  const { runId, runDir } = runState.createRun();
  const share = join(runDir, 'share');
  let front: Front | undefined;
  const stop = async () => {
    await front?.close();
    const left = await runState.cleanUp(runDir);
    if (left.length > 0) log(`[rig] could not remove ${left.join(', ')}`);
    return left;
  };
  try {
    process.env.YANKILOAD_RUN_SECRET ??= randomBytes(36).toString('base64');
    const builtWeb = join(workRoot(), 'build', 'web');
    // The kept build is reused only when it was made from this checkout's source as it is now; the
    // log says which source the shell is served (web/e2e/rig/web-build.ts).
    await webBuild.keptWebBuild(builtWeb, true, (line) => {
      log(`[rig] ${line}`);
    });
    const webDir = join(runDir, 'web');
    cpSync(builtWeb, webDir, { recursive: true });
    const program =
      node === 'test' ? server.serverPrograms().testNode : server.serverPrograms().yanki;
    if (!existsSync(program)) throw new Error(`build the node first (dotnet build): ${program}`);
    const instance = await server.createDatabase(runDir, runId);
    const seeded = await runState.run(
      server.serverPrograms().seed,
      [
        'run',
        '--connection',
        server.connectionString(instance),
        '--users',
        String(USERS),
        '--dm-min',
        '6',
        '--dm-max',
        '8',
        '--groups',
        '0',
        '--channels',
        '0',
        '--channels-1k',
        '0',
        '--messages',
        '3000',
        '--session-hours',
        String(SESSION_HOURS),
        '--report',
        join(runDir, 'seed-report.json'),
      ],
      { timeoutMs: 300_000 },
    );
    if (seeded.code !== 0) throw new Error(`yanki-seed failed:\n${seeded.output.slice(-3000)}`);
    await server.sql(
      instance,
      server.DATABASE,
      "UPDATE users SET is_org_admin = 1 WHERE user_name = N'load-000000';",
    );

    mkdirSync(share, { recursive: true });
    const nodePort = await server.freePort();
    const nodeUrl = `http://127.0.0.1:${String(nodePort)}`;
    front = await startFront(nodePort);
    const settings = [
      'Yanki:Database:MigrateOnStartup=false',
      'Yanki:Server:AllowInsecureHttp=true',
      `Yanki:Server:PublicUrl=${front.origin}`,
      'Yanki:Server:DrainSeconds=0',
      'Yanki:Cluster:Enabled=false',
      'Yanki:Logging:EventLog=false',
      'Yanki:Logging:Console=false',
      `Yanki:Logging:Directory=${join(runDir, 'logs')}`,
      `Yanki:Web:RootPath=${webDir}`,
      `Yanki:Search:IndexDirectory=${join(runDir, 'search')}`,
      'Yanki:Identity:Negotiate:Enabled=false',
      ...(node === 'test'
        ? [`Yanki:Files:ShareUnc=${share}`, 'Yanki:Node:Id=desktop-test-node']
        : []),
    ];
    const args = [
      'serve',
      '--environment',
      'Production',
      '--data-dir',
      join(runDir, 'node'),
      '--role',
      'api,worker,search',
      '--urls',
      nodeUrl,
    ];
    for (const s of settings) args.push('--set', s);
    mkdirSync(join(runDir, 'logs'), { recursive: true });
    const out = openSync(join(runDir, 'logs', 'node-console.txt'), 'a');
    const nodeEnv = server.nodeEnvironment(instance);
    const child = spawn(program, args, {
      env: nodeEnv,
      cwd: runDir,
      windowsHide: true,
      stdio: ['ignore', out, out],
    });
    closeSync(out);
    if (child.pid === undefined) throw new Error('yanki.exe did not start');
    // The clean-up kills a recorded process only under its own image name.
    runState.updateState(
      runDir,
      node === 'test' ? { testNodePid: child.pid } : { nodePid: child.pid },
    );
    const deadline = Date.now() + 120_000;
    for (;;) {
      try {
        const r = await fetch(`${nodeUrl}/readyz`, { signal: AbortSignal.timeout(5000) });
        if (r.status === 200) break;
      } catch {
        // Not yet.
      }
      if (child.exitCode !== null)
        throw new Error(`yanki.exe exited with ${String(child.exitCode)}`);
      if (Date.now() > deadline) throw new Error('node not ready in 120 s');
      await sleep(250);
    }
    const nodeRuntime = await readNodeRuntime(program, child.pid, nodeEnv, join(runDir, 'ps-temp'));
    const running = nodeRuntime.running;
    log(
      `[rig] node program ${nodeRuntime.program}: ${running === null ? `collector not read (${String(nodeRuntime.error)})` : `${running.mode} collector, ${String(running.heaps)} heaps (running process)`}; configured System.GC.Server=${String(nodeRuntime.configured.serverGc)}`,
    );
    const token = (ordinal: number) => rigInfo.sessionToken(ordinal);
    const api = async (ordinal: number, path: string) => {
      const r = await fetch(`${nodeUrl}${path}`, {
        headers: { Authorization: `Bearer ${token(ordinal)}` },
      });
      const text = await r.text();
      return {
        status: r.status,
        body: text.startsWith('{') ? (JSON.parse(text) as unknown) : text,
      };
    };
    const cli = (cliArgs: readonly string[], cliSettings: readonly string[] = []) => {
      const full = [...cliArgs, '--data-dir', join(runDir, 'cli')];
      for (const s of cliSettings) full.push('--set', s);
      return runState.run(server.serverPrograms().yanki, full, {
        env: server.nodeEnvironment(instance),
        cwd: runDir,
        timeoutMs: 120_000,
      });
    };
    log(`[rig] ${node} node at ${nodeUrl}, front (PublicUrl) at ${front.origin}`);
    return { runDir, node, nodeRuntime, share, nodeUrl, front, token, api, cli, stop };
  } catch (error) {
    await stop();
    throw error;
  }
}

/** The ids of user `ordinal`'s conversations (from `/api/v1/sync`). */
export async function conversationsOf(rig: Rig, ordinal: number): Promise<string[]> {
  const sync = await rig.api(ordinal, '/api/v1/sync');
  const list =
    (sync.body as { conversations?: { id?: string; conversationId?: string }[] }).conversations ??
    [];
  return list.map((c) => c.id ?? c.conversationId ?? '').filter((id) => id !== '');
}
