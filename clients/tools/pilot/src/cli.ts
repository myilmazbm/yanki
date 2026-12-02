// The pilot's commands that run from a published build in the work folder (`node <work>\pilot.mjs
// <command>`), so that a running pilot needs nothing from the checkout. Publishing a build is the
// checkout's part (main.ts: start, upgrade).
//
//   init      (start's second step) the folder, the secret, the instance, the database, the people
//   resume    starts the supervisor of an existing pilot (after a stop, a crash or a reboot)
//   stop      stops it: the clients, the seats, the node, the instance
//   status    what runs, each client's last action, the day rows so far, today's report as it is now
//   report    one day's row, read now (provisional unless the day is over)
//   seat      a command of an agent's seat: seat <n> <command> [arguments...]
//   switch    (upgrade's second step) stop, migrate with the new build, start the new build
//   remove    stops the pilot and deletes its instance and its work folder
//   supervise (internal) the supervisor itself
import { randomBytes } from 'node:crypto';
import {
  appendFileSync,
  existsSync,
  mkdirSync,
  readFileSync,
  rmSync,
  writeFileSync,
} from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { parseArgs } from 'node:util';
import {
  deleteInstance,
  isAlive,
  killNode,
  readState,
  run,
} from '../../../apps/web/e2e/rig/run-state.ts';
import {
  createDatabase,
  freePort,
  nodeArguments,
  nodeEnvironment,
  seed,
  sql,
} from '../../../apps/web/e2e/rig/server.ts';
import { tableOf } from './evidence.ts';
import { Journal } from './journal.ts';
import { paths, readJson, readPilot, readSecret, utcDay, workFolder, writeJson } from './layout.ts';
import type { BrowserName, Paths, PilotPerson, PilotState, SupervisorState } from './layout.ts';
import { killTree, processesUnder, startDetached, stopInstance } from './machine.ts';
import { evidenceFor, readDays, runningSupervisor, supervise } from './supervisor.ts';

const DATABASE = 'yanki_pilot';
/** Seeded sessions stay usable 60 days (the server's absolute lifetime is 90). */
const SESSION_HOURS = 60 * 24;

/** Made-up names (like every seeded user), so that agents and people find each other by name. */
const FIRST = [
  'Ada',
  'Can',
  'Deniz',
  'Ece',
  'Emre',
  'Elif',
  'Kaan',
  'Selin',
  'Mert',
  'Zeynep',
  'Burak',
  'Derya',
  'Onur',
  'İpek',
  'Tolga',
  'Aslı',
  'Umut',
  'Gizem',
  'Barış',
  'Seda',
  'Cem',
  'Nil',
  'Arda',
  'Pelin',
  'Ozan',
  'Ebru',
  'Kerem',
  'Merve',
  'Sinan',
  'Tuğba',
  'Efe',
  'Yasemin',
];
const LAST = [
  'Pilotoğlu',
  'Denemeci',
  'Örnekçi',
  'Sınamacı',
  'Yankılı',
  'Taslakçı',
  'Kayıtlı',
  'Ölçümcü',
];

function nameOf(ordinal: number): string {
  if (ordinal === 0) return 'Pilot Yöneticisi';
  const first = FIRST[(ordinal - 1) % FIRST.length] ?? 'Kişi';
  const last = LAST[Math.floor((ordinal - 1) / FIRST.length) % LAST.length] ?? 'Pilot';
  return `${first} ${last}`;
}

const LAUNCHER = `// The pilot's commands: node pilot.mjs <command> (docs/m3-pilot.md). Runs the current build's rig.
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
process.env.YANKIPILOT_WORK = import.meta.dirname;
const state = JSON.parse(readFileSync(join(import.meta.dirname, 'state', 'pilot.json'), 'utf8'));
await import(pathToFileURL(join(import.meta.dirname, 'builds', state.currentBuild, 'pilot', 'pilot.mjs')).href);
`;

function say(line: string): void {
  console.log(line);
}

/** Gives the file to the current user alone (inheritance off, one grant). */
async function ownerOnly(file: string): Promise<void> {
  const user = `${process.env.USERDOMAIN ?? ''}\\${process.env.USERNAME ?? ''}`;
  const result = await run('icacls', [file, '/inheritance:r', '/grant:r', `${user}:F`]);
  if (result.code !== 0) throw new Error(`icacls failed: ${result.output.trim()}`);
}

async function init(
  p: Paths,
  build: string,
  clients: number,
  seats: number,
  tour: boolean,
): Promise<void> {
  if (existsSync(p.pilotFile)) throw new Error(`${p.work} already holds a pilot: use resume.`);
  if (!existsSync(join(p.build(build), 'server', 'yanki.exe')))
    throw new Error(`build ${build} is not in ${p.builds}`);
  for (const dir of [p.state, p.secretDir, p.profiles, p.journal, p.evidence, p.raw, p.node])
    mkdirSync(dir, { recursive: true });

  const secret = randomBytes(36).toString('base64');
  writeFileSync(p.secret, secret);
  await ownerOnly(p.secret);

  const instance = `YankiPilot-${randomBytes(3).toString('hex')}`;
  say(`LocalDB instance ${instance}, database ${DATABASE} (files in ${p.db})`);
  await createDatabase(p.work, 'pilot', { instance, database: DATABASE });
  const users = 1 + clients + seats;
  process.env.YANKILOAD_RUN_SECRET = secret;
  try {
    await seed(p.work, instance, users, {
      program: join(p.build(build), 'seed', 'yanki-seed.exe'),
      database: DATABASE,
      sessionHours: SESSION_HOURS,
    });
  } finally {
    delete process.env.YANKILOAD_RUN_SECRET;
  }
  const people: PilotPerson[] = [];
  for (let ordinal = 0; ordinal < users; ordinal += 1) {
    const role = ordinal === 0 ? 'admin' : ordinal <= clients ? 'client' : 'seat';
    const browser: BrowserName = ordinal % 2 === 1 ? 'msedge' : 'chrome';
    people.push({
      ordinal,
      role,
      name: nameOf(ordinal),
      ...(role === 'admin' ? {} : { browser }),
    });
  }
  const updates = people
    .map(
      (person) =>
        `UPDATE users SET display_name = N'${person.name}' WHERE user_name = N'load-${String(person.ordinal).padStart(6, '0')}';`,
    )
    .join(' ');
  await sql(instance, DATABASE, `SET NOCOUNT ON; ${updates}`);
  await stopInstance(instance);

  const now = new Date().toISOString();
  const state: PilotState = {
    createdAt: now,
    port: await freePort(),
    instance,
    database: DATABASE,
    people,
    currentBuild: build,
    builds: [{ id: build, at: now }],
    ...(tour ? { tour: true } : {}),
  };
  writeJson(p.pilotFile, state);
  writeFileSync(p.launcher, LAUNCHER);
  say(
    `pilot ready: ${String(clients)} clients, ${String(seats)} seats, node on 127.0.0.1:${String(state.port)}`,
  );
}

async function resume(p: Paths, confine: string | undefined, pauseFile: string | undefined) {
  const pilot = readPilot(p);
  const running = await runningSupervisor(p);
  if (running !== null) {
    say(`already running (supervisor ${String(running.pid)}, ${running.phase})`);
    return;
  }
  const journal = new Journal(p.journal);
  const previous = readJson<SupervisorState>(p.supervisorFile);
  if (previous !== null && previous.stoppedAt === undefined) {
    journal.write('supervisor-lost', { previousPid: previous.pid, lastAlive: previous.aliveAt });
    // Also on the day the run died (its last sign of life), so that day's row shows the gap.
    const lastAlive = new Date(previous.aliveAt);
    if (!Number.isNaN(lastAlive.getTime()) && utcDay(lastAlive) !== utcDay(new Date()))
      journal.write(
        'supervisor-lost',
        {
          previousPid: previous.pid,
          lastAlive: previous.aliveAt,
          foundAt: new Date().toISOString(),
        },
        lastAlive,
      );
  }
  await cleanLeftovers(p);

  const bundle = join(p.build(pilot.currentBuild), 'pilot', 'pilot.mjs');
  const { pid, how } = await startDetached(
    process.execPath,
    [
      bundle,
      'supervise',
      '--work',
      p.work,
      ...(confine === undefined ? [] : ['--confine', confine]),
      ...(pauseFile === undefined ? [] : ['--pause-file', pauseFile]),
      ...(allowElevated ? ['--allow-elevated'] : []),
    ],
    p.work,
    allowElevated,
  );
  say(
    `supervisor ${String(pid)} started by ${how === 'wmi' ? 'WMI' : 'the desktop shell (an ordinary token)'} (build ${pilot.currentBuild}); waiting for it to come up`,
  );
  const deadline = Date.now() + 15 * 60_000;
  let last = '';
  while (Date.now() < deadline) {
    await sleep(2_000);
    const state = readJson<SupervisorState>(p.supervisorFile);
    if (state?.pid !== pid) continue;
    const line = `${state.phase}${state.problem === undefined ? '' : `: ${state.problem}`}`;
    if (line !== last) say(`  ${line}`);
    last = line;
    if (state.phase === 'up' || state.phase === 'paused') return;
    if (state.phase === 'stopped') throw new Error('the supervisor stopped while starting');
    if (state.problem !== undefined)
      throw new Error(`the supervisor met a problem: ${state.problem}`);
    if ((await runningSupervisor(p)) === null)
      throw new Error(`the supervisor ended while starting; see ${p.supervisorLog}`);
  }
  throw new Error(`the supervisor did not come up in 15 minutes; see ${p.supervisorLog}`);
}

/** What a crashed run may have left: the supervisor, the node, the browsers. */
async function cleanLeftovers(p: Paths): Promise<void> {
  const previous = readJson<SupervisorState>(p.supervisorFile);
  if (
    previous !== null &&
    previous.stoppedAt === undefined &&
    (await runningSupervisor(p)) !== null
  )
    await killTree(previous.pid);
  await killNode(readState(p.node)?.nodePid);
  for (const pid of await processesUnder(p.profiles, ['msedge.exe', 'chrome.exe']))
    await killTree(pid);
}

async function control(state: SupervisorState, p: Paths, method: string, path: string) {
  const token = readFileSync(p.controlToken, 'utf8').trim();
  return fetch(`http://127.0.0.1:${String(state.controlPort)}${path}`, {
    method,
    headers: { 'x-pilot-token': token },
    signal: AbortSignal.timeout(30_000),
  });
}

async function stop(p: Paths): Promise<void> {
  const pilot = readPilot(p);
  const state = await runningSupervisor(p);
  if (state === null) {
    say('the pilot is not running');
    await cleanLeftovers(p);
    await stopInstance(pilot.instance);
    return;
  }
  say(`stopping supervisor ${String(state.pid)} (the clients finish what they are doing)`);
  await control(state, p, 'POST', '/stop').catch(() => null);
  const deadline = Date.now() + 4 * 60_000;
  while (Date.now() < deadline && (await runningSupervisor(p)) !== null) await sleep(2_000);
  if ((await runningSupervisor(p)) !== null) {
    say('the supervisor did not stop in four minutes: ending it and what it started');
    await killTree(state.pid);
    new Journal(p.journal).write('supervisor-stop', { reason: 'forced by the stop command' });
    writeJson(p.supervisorFile, {
      ...state,
      phase: 'stopped',
      stoppedAt: new Date().toISOString(),
    });
  }
  await cleanLeftovers(p);
  await stopInstance(pilot.instance);
  say('stopped');
}

async function status(p: Paths): Promise<void> {
  const pilot = readPilot(p);
  const state = await runningSupervisor(p);
  say(`work folder ${p.work}`);
  say(
    `build ${pilot.currentBuild}; node http://127.0.0.1:${String(pilot.port)}; instance ${pilot.instance}`,
  );
  if (state === null) {
    const last = readJson<SupervisorState>(p.supervisorFile);
    say(
      `not running${last === null ? '' : ` (last supervisor ${String(last.pid)}: ${last.phase}, last sign of life ${last.aliveAt}${last.stoppedAt === undefined ? ', it did not stop by a command' : ''})`}`,
    );
  } else {
    say(`running: supervisor ${String(state.pid)} since ${state.startedAt}, ${state.phase}`);
    try {
      const answer = (await (await control(state, p, 'GET', '/status')).json()) as {
        nodePid: number | null;
        confine: string | null;
        affinity: string | null;
        elevated: boolean | null;
        clients: {
          ordinal: number;
          name: string;
          browser: string;
          phase: string;
          action: string | null;
          lastActionAt: string | null;
          actions: number;
          failures: number;
          recoveries: number;
          unsettled?: number;
        }[];
        seats: { ordinal: number; name: string; running: boolean }[];
      };
      say(
        `node pid ${String(answer.nodePid)}; confinement ${answer.confine ?? 'off'}; processors (mask) ${answer.affinity ?? 'unknown'}; token ${answer.elevated === null ? 'unknown' : answer.elevated ? 'ELEVATED' : 'not elevated'}`,
      );
      for (const client of answer.clients)
        say(
          `  client ${String(client.ordinal).padStart(2)} ${client.name.padEnd(22)} ${client.browser.padEnd(6)} ${client.phase.padEnd(8)} ${String(client.actions).padStart(5)} actions ${String(client.failures).padStart(3)} failed ${String(client.recoveries).padStart(3)} recovered ${String(client.unsettled ?? 0).padStart(2)} queued  ${client.action ?? ''}`,
        );
      for (const seat of answer.seats)
        say(
          `  seat   ${String(seat.ordinal).padStart(2)} ${seat.name.padEnd(22)} ${seat.running ? 'open' : 'NOT OPEN'}`,
        );
    } catch (error) {
      say(`(the supervisor did not answer: ${String(error)})`);
    }
  }
  const days = readDays(p);
  if (days.length > 0) say(`\nrecorded days\n${tableOf(days)}`);
  if (state?.phase === 'up') {
    const row = await evidenceFor(
      p,
      pilot,
      new Journal(p.journal),
      readSecret(p),
      utcDay(new Date()),
      false,
    );
    say(`\ntoday so far (provisional)\n${tableOf([row])}`);
  }
  // The week's rule (P21, docs/m3-pilot.md §3): a day's traffic is judged by the next day's row.
  const first = new Journal(p.journal).days()[0];
  if (first !== undefined) {
    const at = (offset: number) =>
      new Date(Date.parse(`${first}T00:00:00Z`) + offset * 24 * 3600_000)
        .toISOString()
        .slice(0, 10);
    say(
      `\nthe week: traffic of ${at(0)} to ${at(6)} (days 1-7) is judged by the rows of ${at(1)} to ${at(7)}; ` +
        `${at(0)}'s row is the baseline. Keep the clients open until ${at(7)}'s row is written ` +
        `(${at(8)} about 01:30 UTC, about 06:00 UTC when a failed first reading is read again); ` +
        `a final stop before that leaves ${at(6)}'s traffic unproven.`,
    );
  }
}

async function report(p: Paths, day: string): Promise<void> {
  const pilot = readPilot(p);
  const final = day < utcDay(new Date());
  const row = await evidenceFor(p, pilot, new Journal(p.journal), readSecret(p), day, false);
  say(tableOf([{ ...row, final }]));
  for (const person of row.people)
    say(
      `  ${person.role.padEnd(6)} ${String(person.ordinal).padStart(2)} ${person.name.padEnd(22)} ${person.signedIn ? 'open' : 'not open'}  rows ${String(person.rows)}  audits ${String(person.auditsCompleted)}  mismatches ${String(person.mismatches)}  failed ${String(person.failedOperations)}  ${person.covered ? 'covered' : 'NOT COVERED'}`,
    );
}

async function seatCommand(p: Paths, args: readonly string[]): Promise<void> {
  const [seat, command, ...rest] = args;
  if (seat === undefined || !/^\d+$/.test(seat))
    throw new Error('seat <n> <command> [arguments...]');
  const state = await runningSupervisor(p);
  if (state === null) throw new Error('the pilot is not running');
  const response = await fetch(`http://127.0.0.1:${String(state.seatPort)}/seat/${seat}`, {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ command: command ?? 'look', args: rest }),
    signal: AbortSignal.timeout(180_000),
  });
  say(await response.text());
}

async function migrate(p: Paths, pilot: PilotState, build: string): Promise<void> {
  const args = nodeArguments({
    runDir: p.node,
    instance: pilot.instance,
    port: pilot.port,
    webDir: join(p.build(build), 'server', 'web'),
  });
  args[0] = 'migrate';
  const result = await run(join(p.build(build), 'server', 'yanki.exe'), args, {
    env: nodeEnvironment(pilot.instance, pilot.database),
    cwd: p.node,
    timeoutMs: 600_000,
  });
  say(result.output.trim().replace(/^/gm, '  '));
  if (result.code !== 0) throw new Error(`yanki migrate exited with ${String(result.code)}`);
}

async function switchBuild(
  p: Paths,
  build: string,
  confine: string | undefined,
  pauseFile: string | undefined,
) {
  const pilot = readPilot(p);
  if (!existsSync(join(p.build(build), 'server', 'yanki.exe')))
    throw new Error(`build ${build} is not in ${p.builds}`);
  const running = await runningSupervisor(p);
  const keep = running ?? readJson<SupervisorState>(p.supervisorFile);
  await stop(p);
  say(`migrating the database with build ${build}`);
  await migrate(p, pilot, build);
  await stopInstance(pilot.instance);
  writeJson(p.pilotFile, {
    ...pilot,
    currentBuild: build,
    builds: [...pilot.builds, { id: build, at: new Date().toISOString() }],
  });
  new Journal(p.journal).write('upgrade', { from: pilot.currentBuild, to: build });
  say(`build ${pilot.currentBuild} -> ${build}`);
  // The processor binding is not carried over: without --confine the new build runs unbound.
  await resume(p, confine, pauseFile ?? keep?.pauseFile);
}

async function remove(p: Paths): Promise<void> {
  const pilot = readJson<PilotState>(p.pilotFile);
  if (pilot !== null) {
    await stop(p);
    await deleteInstance(pilot.instance);
    say(`LocalDB instance ${pilot.instance} deleted`);
  }
  for (let attempt = 0; attempt < 20; attempt += 1) {
    try {
      rmSync(p.work, { recursive: true, force: true });
      break;
    } catch {
      await sleep(1_000);
    }
  }
  say(existsSync(p.work) ? `could not remove all of ${p.work}` : `${p.work} removed`);
}

/**
 * The commands that create, start, stop or delete the LocalDB instance run where the supervisor
 * runs: in a process WMI starts. A shell inside a packaged application (the Claude app) sees a
 * private copy of the user's registry, in which `sqllocaldb` keeps its instances; an instance made
 * there does not exist for the supervisor (seen on 2026-12-01). Started through WMI, every command
 * sees the user's own registry, whoever runs it.
 */
/** `--allow-elevated`: an elevated caller starts the pilot elevated (refused otherwise). */
let allowElevated = false;

const OUTSIDE = new Set(['init', 'stop', 'switch', 'remove']);

async function runOutside(p: Paths, argv: readonly string[]): Promise<number> {
  // Outside the work folder: `remove` deletes that folder.
  const log = join(
    tmpdir(),
    `yanki-pilot-command-${String(Date.now())}-${String(process.pid)}.log`,
  );
  writeFileSync(log, '');
  const script = process.argv[1];
  if (script === undefined) throw new Error('no script path');
  // Not in the work folder either: a process's current folder cannot be deleted.
  const { pid } = await startDetached(
    process.execPath,
    [script, ...argv, '--work', p.work, '--outside-log', log],
    tmpdir(),
    allowElevated,
  );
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

export async function main(argv: readonly string[]): Promise<void> {
  const [command, ...rest] = argv;
  if (command === 'seat') {
    await seatCommand(paths(workFolder(undefined)), rest);
    return;
  }
  const { values } = parseArgs({
    args: rest,
    allowPositionals: true,
    options: {
      work: { type: 'string' },
      build: { type: 'string' },
      clients: { type: 'string', default: '20' },
      seats: { type: 'string', default: '10' },
      confine: { type: 'string' },
      'pause-file': { type: 'string' },
      day: { type: 'string' },
      yes: { type: 'boolean', default: false },
      'outside-log': { type: 'string' },
      'allow-elevated': { type: 'boolean', default: false },
      'launch-id': { type: 'string' },
      tour: { type: 'boolean', default: false },
    },
  });
  const p = paths(workFolder(values.work));
  allowElevated = values['allow-elevated'];
  if (command !== undefined && OUTSIDE.has(command) && values['outside-log'] === undefined) {
    process.exitCode = await runOutside(p, argv);
    return;
  }
  const outsideLog = values['outside-log'];
  if (outsideLog !== undefined) {
    const write = (...parts: unknown[]) => {
      appendFileSync(outsideLog, `${parts.map(String).join(' ')}\n`);
    };
    console.log = write;
    console.error = write;
  }
  const confine = values.confine;
  const pauseFile = values['pause-file'];
  switch (command) {
    case 'init':
      if (values.build === undefined) throw new Error('init --build <id>');
      await init(p, values.build, Number(values.clients), Number(values.seats), values.tour);
      return;
    case 'resume':
      await resume(p, confine, pauseFile);
      return;
    case 'stop':
      await stop(p);
      return;
    case 'status':
      await status(p);
      return;
    case 'report':
      await report(p, values.day ?? utcDay(new Date()));
      return;
    case 'switch':
      if (values.build === undefined) throw new Error('switch --build <id>');
      await switchBuild(p, values.build, confine, pauseFile);
      return;
    case 'remove':
      if (!values.yes)
        throw new Error('remove deletes the pilot, its database and its records: add --yes');
      await remove(p);
      return;
    case 'supervise':
      await supervise({
        work: p.work,
        ...(confine === undefined ? {} : { confine }),
        ...(pauseFile === undefined ? {} : { pauseFile }),
        allowElevated,
      });
      return;
    case undefined:
    default:
      throw new Error(
        'commands: resume [--confine 24-31] [--pause-file <file>] [--allow-elevated], stop, status, report [--day YYYY-MM-DD], seat <n> <command> ..., remove --yes',
      );
  }
}

main(process.argv.slice(2))
  .catch((error: unknown) => {
    console.error(error instanceof Error ? error.message : String(error));
    process.exitCode = 1;
  })
  .finally(() => {
    // A command run through WMI tells its caller how it ended (runOutside).
    const at = process.argv.indexOf('--outside-log');
    const log = at > 0 ? process.argv[at + 1] : undefined;
    if (log !== undefined)
      appendFileSync(log, `#exit ${String(Number(process.exitCode ?? 0) || 0)}\n`);
  });
