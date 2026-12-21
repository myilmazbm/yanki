// The server side of a run: yanki.exe and yanki-seed built from this checkout, an own LocalDB
// instance with the run's database, the seeded users and their sessions, and one node serving the
// production build of the web application on loopback.
import type { ChildProcess } from 'node:child_process';
import { spawn } from 'node:child_process';
import { mkdirSync, openSync, closeSync } from 'node:fs';
import { createServer } from 'node:net';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { pidFileOf, startWithConsole } from './console.ts';
import { repoRoot } from './paths.ts';
import { isAlive, run, updateState } from './run-state.ts';

export const DATABASE = 'yanki_web_e2e';

/** Build configuration of the server tools: `YANKIE2E_CONFIGURATION`, default Debug. */
export function configuration(): string {
  return process.env.YANKIE2E_CONFIGURATION === 'Release' ? 'Release' : 'Debug';
}

export function serverPrograms(): { yanki: string; seed: string; testNode: string } {
  const bin = (project: string, name: string) =>
    join(repoRoot, 'server', project, 'bin', configuration(), 'net10.0', `${name}.exe`);
  return {
    yanki: bin(join('src', 'Yanki.Server'), 'yanki'),
    seed: bin(join('tools', 'Yanki.Seed'), 'yanki-seed'),
    // The file flows' test node (m4-web-files): yanki.exe's composition with a fake scanner.
    testNode: bin(join('tools', 'Yanki.TestNode'), 'yanki-testnode'),
  };
}

/** The image name of the test node's process (`killNode`). */
export const TEST_NODE_IMAGE = 'yanki-testnode.exe';

/**
 * `dotnet build` of the node and the seed tool, and of the test node when `testNode` (incremental;
 * warnings are errors as in CI).
 */
export async function buildServer(
  log: (line: string) => void,
  options: { testNode?: boolean } = {},
): Promise<void> {
  for (const project of [
    'src/Yanki.Server/Yanki.Server.csproj',
    'tools/Yanki.Seed/Yanki.Seed.csproj',
    ...(options.testNode === true ? ['tools/Yanki.TestNode/Yanki.TestNode.csproj'] : []),
  ]) {
    log(`dotnet build ${project}`);
    const result = await run(
      'dotnet',
      [
        'build',
        join(repoRoot, 'server', project),
        '-c',
        configuration(),
        '-warnaserror',
        '-m:1',
        '-p:NodeReuse=false',
        '-v:m',
        '-nologo',
      ],
      { timeoutMs: 600_000 },
    );
    if (result.code !== 0)
      throw new Error(
        `dotnet build ${project} exited with ${String(result.code)}:\n${result.output.slice(-8000) || '(no output)'}`,
      );
  }
}

export function connectionString(instance: string, database: string = DATABASE): string {
  return `Server=(localdb)\\${instance};Database=${database};Integrated Security=True;TrustServerCertificate=True`;
}

export async function sql(instance: string, database: string, query: string): Promise<string> {
  const result = await run(
    'sqlcmd',
    [
      '-S',
      `(localdb)\\${instance}`,
      '-d',
      database,
      '-E',
      '-b',
      '-I',
      '-W',
      '-h',
      '-1',
      '-Q',
      query,
    ],
    { timeoutMs: 120_000 },
  );
  if (result.code !== 0) throw new Error(`sqlcmd failed: ${result.output.trim()}`);
  return result.output;
}

/** Names a caller other than the flows gives its instance and database (the pilot rig). */
export interface DatabaseNames {
  readonly instance?: string;
  readonly database?: string;
}

/** Another database on the run's instance, its files in the run folder (the test node's). */
export async function createSecondDatabase(
  runDir: string,
  instance: string,
  database: string,
): Promise<void> {
  const files = join(runDir, 'db');
  mkdirSync(files, { recursive: true });
  await sql(
    instance,
    'master',
    `CREATE DATABASE [${database}] ON (NAME = N'${database}', FILENAME = N'${join(files, `${database}.mdf`)}') ` +
      `LOG ON (NAME = N'${database}_log', FILENAME = N'${join(files, `${database}_log.ldf`)}');`,
  );
}

/**
 * An own LocalDB instance and the run's database with its files in the run folder. Recorded in
 * the state before it is created, so a failure half way is still cleaned up.
 */
export async function createDatabase(
  runDir: string,
  runId: string,
  names: DatabaseNames = {},
): Promise<string> {
  const instance = names.instance ?? `YankiWebE2E-${runId}`;
  const database = names.database ?? DATABASE;
  updateState(runDir, { instance });
  const created = await run('sqllocaldb', ['create', instance, '-s'], { timeoutMs: 120_000 });
  if (created.code !== 0) throw new Error(`sqllocaldb create failed: ${created.output.trim()}`);
  const files = join(runDir, 'db');
  mkdirSync(files, { recursive: true });
  await sql(
    instance,
    'master',
    `CREATE DATABASE [${database}] ON (NAME = N'${database}', FILENAME = N'${join(files, `${database}.mdf`)}') ` +
      `LOG ON (NAME = N'${database}_log', FILENAME = N'${join(files, `${database}_log.ldf`)}');`,
  );
  return instance;
}

/**
 * The schema, `users` load users (`load-000000` ...) and one session each, whose tokens derive
 * from the run secret (`YANKILOAD_RUN_SECRET`, docs/load-tools.md). User 0 is an organisation
 * administrator (the admin flows and the revocation of another user's session).
 */
export async function seed(
  runDir: string,
  instance: string,
  users: number,
  options: { program?: string; database?: string; sessionHours?: number } = {},
): Promise<void> {
  const program = options.program ?? serverPrograms().seed;
  const database = options.database ?? DATABASE;
  const result = await run(
    program,
    [
      'run',
      '--connection',
      connectionString(instance, database),
      '--users',
      String(users),
      '--dm-min',
      '0',
      '--dm-max',
      '0',
      '--groups',
      '0',
      '--channels',
      '0',
      '--channels-1k',
      '0',
      '--messages',
      '0',
      '--session-hours',
      String(options.sessionHours ?? 12),
      '--report',
      join(runDir, 'seed-report.json'),
    ],
    { timeoutMs: 300_000 },
  );
  if (result.code !== 0) throw new Error(`yanki-seed failed:\n${result.output.slice(-4000)}`);
  await sql(
    instance,
    database,
    "UPDATE users SET is_org_admin = 1 WHERE user_name = N'load-000000';",
  );
}

export function freePort(): Promise<number> {
  return new Promise((resolve, reject) => {
    const server = createServer();
    server.on('error', reject);
    server.listen(0, '127.0.0.1', () => {
      const address = server.address();
      server.close(() => {
        if (address !== null && typeof address === 'object') resolve(address.port);
        else reject(new Error('no port'));
      });
    });
  });
}

export interface NodeSpec {
  readonly runDir: string;
  readonly instance: string;
  readonly port: number;
  /** The folder of the web build the node serves. */
  readonly webDir: string;
  /** The node program; default this checkout's build (`serverPrograms`). */
  readonly program?: string;
  /** The database on `instance`; default the flows' own. */
  readonly database?: string;
  /** More `--set` settings (the file flows' share and scanning). */
  readonly settings?: readonly string[];
  /** The state file's key of its process; default `nodePid`. */
  readonly pidKey?: 'nodePid' | 'testNodePid' | 'mediaNodePid';
  /**
   * Suffix of the node's own folders in the run folder (data, search index, logs); default none.
   * A second node of the same run must have its own: two nodes on one index root fight for the
   * rebuild lock and one may serve the other's database.
   */
  readonly folderSuffix?: string;
  /**
   * Arguments after the node's own (the test node's `--scan-hold-file`, which it takes off before
   * the product's command line sees them).
   */
  readonly extraArguments?: readonly string[];
  /**
   * Outlives the process that starts it (the media node, started from a test worker): on Windows a
   * child that is not detached is in libuv's kill-on-close job of its starter and dies when that
   * process exits. Stopped like the others, by process id (teardown, watchdog, sweep).
   */
  readonly detached?: boolean;
}

/** The node's own folders in the run folder. */
export function nodeFolders(spec: NodeSpec): { data: string; search: string; logs: string } {
  const suffix = spec.folderSuffix ?? '';
  return {
    data: join(spec.runDir, `node${suffix}`),
    search: join(spec.runDir, `search${suffix}`),
    logs: join(spec.runDir, `logs${suffix}`),
  };
}

/** The production node: production environment and policy, loopback only, all in the run folder. */
export function nodeArguments(spec: NodeSpec): string[] {
  const url = `http://127.0.0.1:${String(spec.port)}`;
  const folders = nodeFolders(spec);
  const settings = [
    'Yanki:Database:MigrateOnStartup=false',
    // Loopback without TLS: the browser treats 127.0.0.1 as a secure context (cookies, Web Locks).
    'Yanki:Server:AllowInsecureHttp=true',
    `Yanki:Server:PublicUrl=${url}`,
    'Yanki:Server:DrainSeconds=0',
    'Yanki:Cluster:Enabled=false',
    'Yanki:Logging:EventLog=false',
    'Yanki:Logging:Console=false',
    `Yanki:Logging:Directory=${folders.logs}`,
    `Yanki:Web:RootPath=${spec.webDir}`,
    `Yanki:Search:IndexDirectory=${folders.search}`,
    // A closed minute's metrics are written within 10 s of its end (the option's least; a row is
    // still one minute), not up to a minute later: the admin flow waits for the first one.
    'Yanki:Operations:MetricsFlushIntervalSeconds=10',
    // The loss audit is on, as in the pilot (it is off by default): B12 follows a person's audit
    // to the panel, B10 reads "on".
    'Yanki:Operations:LossAuditEnabled=true',
    ...(spec.settings ?? []),
  ];
  return [
    'serve',
    '--environment',
    'Production',
    '--data-dir',
    folders.data,
    '--role',
    'api,worker,search',
    '--urls',
    url,
    ...settings.flatMap((setting) => ['--set', setting]),
    ...(spec.extraArguments ?? []),
  ];
}

/** The node's environment: nothing inherited maps into its configuration, no run secret. */
export function nodeEnvironment(instance: string, database: string = DATABASE): NodeJS.ProcessEnv {
  const env: NodeJS.ProcessEnv = {};
  for (const [key, value] of Object.entries(process.env)) {
    const upper = key.toUpperCase();
    if (
      upper.startsWith('YANKI_') ||
      upper.startsWith('YANKI__') ||
      upper.startsWith('YANKILOAD_') ||
      upper.startsWith('YANKIE2E_') ||
      upper === 'ASPNETCORE_ENVIRONMENT' ||
      upper === 'DOTNET_ENVIRONMENT'
    )
      continue;
    env[key] = value;
  }
  env.YANKI_Database__ConnectionString = connectionString(instance, database);
  return env;
}

/** Starts the node and resolves once `/readyz` answers 200. */
export async function startNode(spec: NodeSpec): Promise<ChildProcess> {
  const yanki = spec.program ?? serverPrograms().yanki;
  const { logs } = nodeFolders(spec);
  mkdirSync(logs, { recursive: true });
  const out = openSync(join(logs, 'node-console.txt'), 'a');
  const child = spawn(yanki, nodeArguments(spec), {
    env: nodeEnvironment(spec.instance, spec.database),
    cwd: spec.runDir,
    windowsHide: true,
    detached: spec.detached === true,
    stdio: ['ignore', out, out],
  });
  closeSync(out);
  if (child.pid === undefined) throw new Error('yanki.exe did not start');
  if (spec.detached === true) child.unref();
  updateState(spec.runDir, { [spec.pidKey ?? 'nodePid']: child.pid });
  const exited = new Promise<number>((resolve) => {
    child.on('exit', (code) => {
      resolve(code ?? -1);
    });
  });
  const deadline = Date.now() + 120_000;
  const base = `http://127.0.0.1:${String(spec.port)}`;
  for (;;) {
    const code = await Promise.race([exited, sleep(250).then(() => null)]);
    if (code !== null) throw new Error(`yanki.exe exited with ${String(code)}; see ${logs}`);
    try {
      const response = await fetch(`${base}/readyz`, { signal: AbortSignal.timeout(5_000) });
      if (response.status === 200) return child;
    } catch {
      // Not listening yet.
    }
    if (Date.now() > deadline) throw new Error(`yanki.exe was not ready in 120 s; see ${logs}`);
  }
}

/**
 * Starts the node like `startNode`, but with a hidden console of its own (rig/console.ts): it outlives its
 * starter as a detached one does, and it can be stopped in order (Ctrl+C: the drain, then the exit), not only
 * killed (the media node, m5-e2e-api-restart). Its console output is not kept (the node's own log is).
 * Resolves with its process id once `/readyz` answers 200.
 */
export async function startNodeWithConsole(spec: NodeSpec): Promise<number> {
  const { logs } = nodeFolders(spec);
  mkdirSync(logs, { recursive: true });
  const key = spec.pidKey ?? 'nodePid';
  const pid = await startWithConsole({
    program: spec.program ?? serverPrograms().yanki,
    args: nodeArguments(spec),
    env: nodeEnvironment(spec.instance, spec.database),
    cwd: spec.runDir,
    pidFile: pidFileOf(spec.runDir, key),
  });
  updateState(spec.runDir, { [key]: pid });
  const deadline = Date.now() + 120_000;
  const base = `http://127.0.0.1:${String(spec.port)}`;
  for (;;) {
    if (!isAlive(pid)) throw new Error(`yanki.exe exited; see ${logs}`);
    try {
      const response = await fetch(`${base}/readyz`, { signal: AbortSignal.timeout(5_000) });
      if (response.status === 200) return pid;
    } catch {
      // Not listening yet.
    }
    if (Date.now() > deadline) throw new Error(`yanki.exe was not ready in 120 s; see ${logs}`);
    await sleep(100);
  }
}
