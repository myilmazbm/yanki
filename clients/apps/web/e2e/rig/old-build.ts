// The web build of an earlier commit, made on demand and kept (flows.md, A16: the M3 tab of a
// storage upgrade runs the M3 build people really used). The commit's `clients` folder comes out
// of the repository with `git archive` (nothing is checked out, no worktree is registered), is
// installed with its own frozen lockfile (packages from the workspace's store where it has them)
// and built with its own Vite config; only the build output is kept, under the work root, in a
// folder named by the full commit hash. A copy is used only when its record names that commit and
// every file still has the digest written when it was built; anything else is removed and built
// again, and a build that fails leaves nothing that could be taken for a finished one.
import { createHash, randomBytes } from 'node:crypto';
import { createRequire } from 'node:module';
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
import { dirname, join, relative, sep } from 'node:path';
import { repoRoot, workRoot } from './paths.ts';
import { run } from './run-state.ts';

/**
 * The M3 web build the pilot ran and people used (`docs/m3-pilot.md`; its local store is schema 2).
 * The full hash: the cache is keyed by it.
 */
export const M3_COMMIT = '32afef46ebc74915d4af967e8099f59e40ef9a58';

/** The record of a finished build, written last. */
const RECORD = 'build.json';

interface BuildRecord {
  readonly commit: string;
  /** Every file of `web/` (forward slashes) and its SHA-256. */
  readonly files: Record<string, string>;
}

/** The folder the builds of earlier commits are kept in. */
export function oldBuildsRoot(): string {
  return join(workRoot(), 'old-builds');
}

function digest(path: string): string {
  return createHash('sha256').update(readFileSync(path)).digest('hex');
}

function listFiles(root: string): string[] {
  const files: string[] = [];
  const walk = (dir: string) => {
    for (const name of readdirSync(dir)) {
      const path = join(dir, name);
      if (statSync(path).isDirectory()) walk(path);
      else files.push(relative(root, path).split(sep).join('/'));
    }
  };
  walk(root);
  return files.sort();
}

/** Why the kept copy cannot be used, or `null` when it can. */
function checkKept(folder: string, commit: string): string | null {
  const recordPath = join(folder, RECORD);
  if (!existsSync(recordPath)) return 'no build record';
  let record: BuildRecord;
  try {
    record = JSON.parse(readFileSync(recordPath, 'utf8')) as BuildRecord;
  } catch {
    return 'build record unreadable';
  }
  if (record.commit !== commit) return `build record names ${record.commit}`;
  const web = join(folder, 'web');
  if (!existsSync(join(web, 'index.html'))) return 'no index.html';
  const present = listFiles(web);
  const expected = Object.keys(record.files).sort();
  if (present.join('\n') !== expected.join('\n')) return 'files differ from the record';
  for (const file of expected)
    if (digest(join(web, file)) !== record.files[file]) return `${file} changed`;
  return null;
}

/** pnpm as this process was started by (`pnpm e2e`), else the one on the path. */
function pnpmCommand(): { file: string; prefix: string[] } {
  const execPath = process.env.npm_execpath;
  if (execPath !== undefined && /pnpm/i.test(execPath) && /\.c?js$/i.test(execPath))
    return { file: process.execPath, prefix: [execPath] };
  return process.platform === 'win32'
    ? { file: process.env.ComSpec ?? 'cmd.exe', prefix: ['/d', '/s', '/c', 'pnpm'] }
    : { file: 'pnpm', prefix: [] };
}

/** The environment of the old build's tools: nothing of the node's or the run's. */
function buildEnvironment(): NodeJS.ProcessEnv {
  const env: NodeJS.ProcessEnv = {};
  for (const [key, value] of Object.entries(process.env)) {
    const upper = key.toUpperCase();
    if (
      upper.startsWith('YANKI') ||
      upper.startsWith('VITE_') ||
      upper.startsWith('NPM_') ||
      upper.startsWith('PNPM_') ||
      upper === 'NODE_OPTIONS'
    )
      continue;
    env[key] = value;
  }
  return env;
}

async function step(
  what: string,
  file: string,
  args: readonly string[],
  cwd: string,
  timeoutMs: number,
): Promise<void> {
  const result = await run(file, args, { cwd, env: buildEnvironment(), timeoutMs });
  if (result.code !== 0)
    throw new Error(
      `${what} exited with ${String(result.code)}:\n${result.output.slice(-4000) || '(no output)'}`,
    );
}

/** Builds `commit`'s web application into `staging/web`; leaves the record to the caller. */
async function build(commit: string, staging: string, log: (line: string) => void): Promise<void> {
  const resolved = await run('git', [
    '-C',
    repoRoot,
    'rev-parse',
    '--verify',
    `${commit}^{commit}`,
  ]);
  if (resolved.code !== 0 || resolved.output.trim() !== commit)
    throw new Error(
      `commit ${commit} is not in this repository (${resolved.output.trim() || 'not found'}); ` +
        'a shallow clone must fetch it first',
    );
  const archive = join(staging, 'clients.tar');
  log(`git archive ${commit.slice(0, 10)} clients`);
  await step(
    'git archive',
    'git',
    ['-C', repoRoot, 'archive', '--format=tar', `--output=${archive}`, commit, 'clients'],
    staging,
    120_000,
  );
  // A relative name: a GNU tar first on the path reads `C:` as a remote host.
  await step('tar', 'tar', ['-xf', 'clients.tar'], staging, 300_000);
  rmSync(archive, { force: true });
  const clients = join(staging, 'clients');
  const pnpm = pnpmCommand();
  log('pnpm install (frozen lockfile, the web application and what it uses)');
  await step(
    'pnpm install',
    pnpm.file,
    [
      ...pnpm.prefix,
      'install',
      '--frozen-lockfile',
      '--prefer-offline',
      '--filter',
      '@yanki/web...',
    ],
    clients,
    900_000,
  );
  const webRoot = join(clients, 'apps', 'web');
  const vite = join(
    dirname(createRequire(join(webRoot, 'package.json')).resolve('vite/package.json')),
    'bin',
    'vite.js',
  );
  log('vite build');
  await step(
    'vite build',
    process.execPath,
    [vite, 'build', '--outDir', join(staging, 'web'), '--emptyOutDir', '--logLevel', 'warn'],
    webRoot,
    600_000,
  );
  if (!existsSync(join(staging, 'web', 'index.html')))
    throw new Error('vite build wrote no index.html');
}

/**
 * The folder of `commit`'s web build (an `index.html` and its assets), built first unless a kept,
 * intact copy exists. Throws with the reason when it cannot be built.
 */
export async function oldWebBuild(
  commit: string = M3_COMMIT,
  log: (line: string) => void = () => undefined,
): Promise<string> {
  if (!/^[0-9a-f]{40}$/.test(commit)) throw new Error(`not a full commit hash: ${commit}`);
  const root = oldBuildsRoot();
  const folder = join(root, commit);
  if (existsSync(folder)) {
    const problem = checkKept(folder, commit);
    if (problem === null) return join(folder, 'web');
    log(`kept build of ${commit.slice(0, 10)} not used (${problem}); building again`);
    rmSync(folder, { recursive: true, force: true });
  }
  // Leftovers of builds that stopped half way an hour ago or more (never a finished one: those
  // have no suffix; a younger one may be another run's build in progress).
  if (existsSync(root))
    for (const name of readdirSync(root)) {
      const path = join(root, name);
      if (name.startsWith(`${commit}.building-`) && Date.now() - statSync(path).mtimeMs > 3_600_000)
        rmSync(path, { recursive: true, force: true });
    }
  const staging = join(root, `${commit}.building-${randomBytes(4).toString('hex')}`);
  mkdirSync(staging, { recursive: true });
  try {
    await build(commit, staging, log);
    // Only the build output is kept: the sources and their packages go.
    rmSync(join(staging, 'clients'), { recursive: true, force: true });
    const web = join(staging, 'web');
    const files: Record<string, string> = {};
    for (const file of listFiles(web)) files[file] = digest(join(web, file));
    writeFileSync(join(staging, RECORD), JSON.stringify({ commit, files } satisfies BuildRecord));
    try {
      renameSync(staging, folder);
    } catch (error) {
      // Another run (another checkout's flows) finished the same build first: its copy is used
      // when it checks.
      if (!existsSync(folder)) throw error;
      rmSync(staging, { recursive: true, force: true });
    }
  } catch (error) {
    rmSync(staging, { recursive: true, force: true });
    throw error;
  }
  const problem = checkKept(folder, commit);
  if (problem !== null) throw new Error(`the build of ${commit} does not check: ${problem}`);
  return join(folder, 'web');
}
