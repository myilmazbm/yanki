// The pilot's commands from the checkout (docs/m3-pilot.md):
//
//   node clients/tools/pilot/src/main.ts start   --work <folder> [--clients 20] [--seats 10] [--confine 24-31] [--pause-file <file>] [--tour]
//   node clients/tools/pilot/src/main.ts upgrade --work <folder> [--confine 24-31] [--pause-file <file>]
//   node clients/tools/pilot/src/main.ts publish --work <folder>
//   node clients/tools/pilot/src/main.ts report  --work <folder> [--day YYYY-MM-DD]   (this checkout's reading; reading.ts)
//   node clients/tools/pilot/src/main.ts <resume|stop|status|seat|remove> ...   (the same as node <folder>\pilot.mjs ...)
//
// `start` and `upgrade` publish this checkout into the work folder (the web application's
// production build, yanki.exe published as the pilot guide publishes it, the seed tool, and this
// rig bundled with its one dependency), then hand over to that build's own commands. `--work` may
// be left out when YANKIPILOT_WORK names the folder.
import { spawn } from 'node:child_process';
import { cpSync, existsSync, mkdirSync, rmSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { dirname, join } from 'node:path';
import { parseArgs } from 'node:util';
import { build } from 'esbuild';
import { repoRoot } from '../../../apps/web/e2e/rig/paths.ts';
import { run } from '../../../apps/web/e2e/rig/run-state.ts';
import { buildWeb } from '../../../apps/web/e2e/rig/web-build.ts';
import { paths, readPilot, utcDay, workFolder } from './layout.ts';
import type { Paths } from './layout.ts';
import { endOutsideLog, runOutside, writeToOutsideLog } from './outside.ts';
import { refuseReservedNodePort } from './ports.ts';
import { reportDay, reportNeedsNode } from './reading.ts';
import { refuseWhileReading } from './record.ts';

function say(line: string): void {
  console.log(line);
}

async function step(what: string, work: () => Promise<void>): Promise<void> {
  const started = performance.now();
  say(`${what} ...`);
  await work();
  say(`${what}: ${((performance.now() - started) / 1000).toFixed(0)} s`);
}

async function git(args: readonly string[]): Promise<string> {
  const result = await run('git', ['-C', repoRoot, ...args]);
  if (result.code !== 0) throw new Error(`git ${args.join(' ')}: ${result.output.trim()}`);
  return result.output.trim();
}

async function dotnet(args: readonly string[]): Promise<void> {
  const result = await run('dotnet', args, { timeoutMs: 1_200_000 });
  if (result.code !== 0)
    throw new Error(
      `dotnet ${args.slice(0, 2).join(' ')} exited with ${String(result.code)}:\n${result.output.slice(-6000)}`,
    );
}

/** Publishes this checkout into `builds/<id>`; returns the id. */
async function publish(p: Paths): Promise<string> {
  const commit = await git(['rev-parse', '--short=10', 'HEAD']);
  const dirty = (await git(['status', '--porcelain'])) !== '';
  const stamp = new Date()
    .toISOString()
    .replace(/[-:]/g, '')
    .replace(/\.\d+Z$/, 'Z');
  const id = `${stamp}-${commit}${dirty ? '-dirty' : ''}`;
  const dir = p.build(id);
  mkdirSync(dir, { recursive: true });
  say(`publishing build ${id} into ${dir}`);
  const webDist = join(dir, 'webdist');
  await step('web application (vite build)', () => buildWeb({ outDir: webDist }));
  await step('yanki.exe (dotnet publish, win-x64, self-contained, single file)', () =>
    dotnet([
      'publish',
      join(repoRoot, 'server', 'src', 'Yanki.Server'),
      '-c',
      'Release',
      '-r',
      'win-x64',
      '--self-contained',
      '-p:PublishSingleFile=true',
      '-p:YankiWeb=require',
      `-p:YankiWebDist=${webDist}`,
      '-o',
      join(dir, 'server'),
      '-m:1',
      '-p:NodeReuse=false',
      '-nologo',
      '-v:m',
    ]),
  );
  await step('yanki-seed (dotnet publish)', () =>
    dotnet([
      'publish',
      join(repoRoot, 'server', 'tools', 'Yanki.Seed'),
      '-c',
      'Release',
      '-o',
      join(dir, 'seed'),
      '-m:1',
      '-p:NodeReuse=false',
      '-nologo',
      '-v:m',
    ]),
  );
  await step('the rig (esbuild bundle and playwright-core)', async () => {
    const out = join(dir, 'pilot');
    await build({
      entryPoints: [join(import.meta.dirname, 'cli.ts')],
      bundle: true,
      platform: 'node',
      target: 'node22',
      format: 'esm',
      outfile: join(out, 'pilot.mjs'),
      external: ['playwright-core'],
      logLevel: 'warning',
    });
    const fromHere = createRequire(join(import.meta.dirname, '..', 'package.json'));
    const playwright = dirname(fromHere.resolve('playwright-core/package.json'));
    cpSync(playwright, join(out, 'node_modules', 'playwright-core'), {
      recursive: true,
      dereference: true,
    });
  });
  rmSync(webDist, { recursive: true, force: true });
  writeFileSync(
    join(dir, 'build.json'),
    `${JSON.stringify({ id, commit, dirty, publishedAt: new Date().toISOString() }, null, 2)}\n`,
  );
  return id;
}

function node(script: string, args: readonly string[], work: string): Promise<number> {
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [script, ...args], {
      stdio: 'inherit',
      env: { ...process.env, YANKIPILOT_WORK: work },
    });
    child.on('error', reject);
    child.on('exit', (code) => {
      resolve(code ?? 1);
    });
  });
}

/**
 * `report` runs from the checkout, not from the folder's published rig: a row must be readable
 * while the pilot is down, and a folder published before that could be done (the week of
 * 2026-12-02) has a rig that cannot. The node it starts is still the folder's current build.
 */
async function report(rest: readonly string[]): Promise<number> {
  const { values } = parseArgs({
    args: rest,
    options: {
      work: { type: 'string' },
      day: { type: 'string' },
      'outside-log': { type: 'string' },
      'allow-elevated': { type: 'boolean', default: false },
      // Added by the desktop shell's start (machine.ts, startDetached) to find the process.
      'launch-id': { type: 'string' },
    },
  });
  const p = paths(workFolder(values.work));
  if (!existsSync(p.pilotFile)) throw new Error(`${p.work} holds no pilot.`);
  const day = values.day ?? utcDay(new Date());
  const allowElevated = values['allow-elevated'];
  const log = values['outside-log'];
  if (log === undefined && (await reportNeedsNode(p, day))) {
    // It starts the pilot's instance: from where the supervisor would (outside.ts).
    const script = process.argv[1];
    if (script === undefined) throw new Error('no script path');
    return runOutside(script, ['report', ...rest], p.work, allowElevated);
  }
  if (log !== undefined) writeToOutsideLog(log);
  await reportDay(p, day, say, allowElevated);
  return 0;
}

async function main(argv: readonly string[]): Promise<number> {
  const [command, ...rest] = argv;
  if (command === 'report') return report(rest);
  if (command !== 'start' && command !== 'upgrade' && command !== 'publish') {
    // Everything else is the work folder's own command.
    const work = workFolder(rest.includes('--work') ? rest[rest.indexOf('--work') + 1] : undefined);
    const p = paths(work);
    if (!existsSync(p.launcher)) throw new Error(`${work} holds no pilot: start one first.`);
    // A folder's rig published before the check existed would try the node and fail on it.
    if (command === 'resume' || command === 'stop' || command === 'remove')
      await refuseWhileReading(p, command);
    if (command === 'resume') await refuseReservedNodePort(readPilot(p).port);
    return node(p.launcher, argv, work);
  }
  const { values } = parseArgs({
    args: rest,
    options: {
      work: { type: 'string' },
      clients: { type: 'string', default: '20' },
      seats: { type: 'string', default: '10' },
      confine: { type: 'string' },
      'pause-file': { type: 'string' },
      'allow-elevated': { type: 'boolean', default: false },
      tour: { type: 'boolean', default: false },
    },
  });
  const p = paths(workFolder(values.work));
  const options = [
    ...(values.confine === undefined ? [] : ['--confine', values.confine]),
    ...(values['pause-file'] === undefined ? [] : ['--pause-file', values['pause-file']]),
    ...(values['allow-elevated'] ? ['--allow-elevated'] : []),
  ];
  if (command === 'start' && existsSync(p.pilotFile))
    throw new Error(`${p.work} already holds a pilot: use resume (or upgrade).`);
  if (command === 'upgrade' && !existsSync(p.pilotFile))
    throw new Error(`${p.work} holds no pilot: start one first.`);
  // Before the publishing: the upgraded node could not come up on a port Windows reserved.
  if (command === 'upgrade') {
    await refuseWhileReading(p, command);
    await refuseReservedNodePort(readPilot(p).port);
  }
  const id = await publish(p);
  if (command === 'publish') return 0;
  const bundle = join(p.build(id), 'pilot', 'pilot.mjs');
  if (command === 'upgrade') return node(bundle, ['switch', '--build', id, ...options], p.work);
  const initialised = await node(
    bundle,
    [
      'init',
      '--build',
      id,
      '--clients',
      values.clients,
      '--seats',
      values.seats,
      ...(values.tour ? ['--tour'] : []),
      ...(values['allow-elevated'] ? ['--allow-elevated'] : []),
    ],
    p.work,
  );
  if (initialised !== 0) return initialised;
  return node(bundle, ['resume', ...options], p.work);
}

main(process.argv.slice(2))
  .then((code) => {
    process.exitCode = code;
  })
  .catch((error: unknown) => {
    console.error(error instanceof Error ? error.message : String(error));
    process.exitCode = 1;
  })
  .finally(() => {
    // `report` run outside tells its caller how it ended.
    endOutsideLog(process.argv);
  });
