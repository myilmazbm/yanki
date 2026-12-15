// The production build of the web application into a folder of the caller's choice. One helper
// for the end-to-end rig and the web measurement script (clients/tools/web-perf), so both measure
// and test the build the node serves: `vite build` with the app's own config (source maps out of
// the output, .br and .gz beside each file), only the output folder differs.
//
// A kept build (`keptWebBuild`: the web rig, the desktop harness) carries a record of the source it
// was built from, beside its folder; it is reused only for the same source, and every run says
// which source it serves: a run never tests the build another tree left behind by accident.
import { execFileSync, spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { existsSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { dirname, join } from 'node:path';
import { repoRoot, webRoot } from './paths.ts';

export interface WebBuildOptions {
  /** Where the build goes; emptied first. */
  readonly outDir: string;
  /** Extra environment of the build (`VITE_*` switches). */
  readonly env?: Readonly<Record<string, string>>;
  /** `false` keeps names readable (profiling). Default: the product's minified build. */
  readonly minify?: boolean;
}

/** Runs `vite build` of clients/apps/web; rejects when it fails. */
export function buildWeb(options: WebBuildOptions): Promise<void> {
  const fromWeb = createRequire(join(webRoot, 'package.json'));
  const vite = join(dirname(fromWeb.resolve('vite/package.json')), 'bin', 'vite.js');
  const args = [vite, 'build', '--outDir', options.outDir, '--emptyOutDir', '--logLevel', 'warn'];
  if (options.minify === false) args.push('--minify', 'false');
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, args, {
      cwd: webRoot,
      stdio: 'inherit',
      env: { ...process.env, ...options.env },
      windowsHide: true,
    });
    child.on('error', reject);
    child.on('exit', (code) => {
      if (code === 0) resolve();
      else reject(new Error(`vite build exited with ${String(code)}`));
    });
  });
}

/**
 * What the build is made from, relative to the repository: the web application without its tests
 * and flows, the workspace packages without their tests (their sources are compiled into it) and
 * the lockfile.
 */
const SOURCE_PATHS = ['clients/apps/web', 'clients/packages', 'clients/pnpm-lock.yaml'];
const NOT_SOURCE = /^clients\/(?:apps\/web\/(?:e2e|test)|packages\/[^/]+\/test)\//;

/** The source a build is made from: the checkout, its commit and what differs from the commit. */
export interface WebSource {
  /** The checkout's root, as the rig resolves it. */
  readonly checkout: string;
  readonly commit: string;
  /** Files of the build's source that differ from the commit (changed, added, removed). */
  readonly changed: number;
  /** SHA-256 over the committed files' ids and the changed files' bytes: equal source, equal id. */
  readonly id: string;
}

function git(args: readonly string[]): string {
  return execFileSync('git', ['-C', repoRoot, ...args], {
    encoding: 'utf8',
    windowsHide: true,
    maxBuffer: 64 * 1024 * 1024,
  });
}

/** The source of a build made from this checkout now. */
export function webSource(): WebSource {
  const hash = createHash('sha256');
  const commit = git(['rev-parse', 'HEAD']).trim();
  // Committed files: their blob ids (the tree's content, without reading a file).
  for (const line of git(['ls-tree', '-r', 'HEAD', '--', ...SOURCE_PATHS]).split('\n')) {
    const path = line.slice(line.indexOf('\t') + 1);
    if (line !== '' && !NOT_SOURCE.test(path)) hash.update(`${line}\n`);
  }
  // What differs from the commit, untracked files included (ignored ones, node_modules, are not
  // source): the bytes of each, or its absence.
  const changed = git([
    'status',
    '--porcelain=v1',
    '-z',
    '--untracked-files=all',
    '--no-renames',
    '--',
    ...SOURCE_PATHS,
  ])
    .split('\0')
    .filter((entry) => entry.length > 3)
    .map((entry) => entry.slice(3))
    .filter((path) => !NOT_SOURCE.test(path))
    .sort();
  for (const path of changed) {
    const full = join(repoRoot, path);
    hash.update(`changed ${path}\n`);
    hash.update(existsSync(full) ? readFileSync(full) : 'removed');
  }
  return { checkout: repoRoot, commit, changed: changed.length, id: hash.digest('hex') };
}

/** A source in one line, for the run's log. */
export function describeSource(source: WebSource): string {
  const changes =
    source.changed === 0 ? 'no local changes' : `${String(source.changed)} file(s) changed from it`;
  return `${source.checkout} at ${source.commit.slice(0, 10)} (${changes}; source ${source.id.slice(0, 12)})`;
}

/** The record of a kept build: beside its folder, never in it (the folder is served). */
const recordOf = (outDir: string): string => `${outDir}.source.json`;

function readRecord(outDir: string): WebSource | null {
  try {
    return JSON.parse(readFileSync(recordOf(outDir), 'utf8')) as WebSource;
  } catch {
    return null;
  }
}

/**
 * The kept build in `outDir`, made for this checkout's source: built unless `reuse` and the folder
 * already holds a build of the same source. Logs which source the run serves and, when a kept
 * build is not reused, why. Returns that source.
 */
export async function keptWebBuild(
  outDir: string,
  reuse: boolean,
  log: (line: string) => void,
): Promise<WebSource> {
  const source = webSource();
  const kept = existsSync(join(outDir, 'index.html')) ? readRecord(outDir) : null;
  if (reuse && kept?.id === source.id) {
    log(`web build reused, built from ${describeSource(kept)}`);
    return kept;
  }
  if (reuse)
    log(
      kept === null
        ? 'web build: no kept build of a known source, building'
        : `web build: the kept build is of another source (${describeSource(kept)}), building`,
    );
  // The record goes first and comes back last: a build that stops half way is never taken for one.
  rmSync(recordOf(outDir), { force: true });
  await buildWeb({ outDir });
  writeFileSync(recordOf(outDir), JSON.stringify(source, null, 2));
  log(`web build made from ${describeSource(source)}`);
  return source;
}
