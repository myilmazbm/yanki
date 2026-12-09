// `report --day D`: one day's row, read now. While the supervisor runs, from the pilot's node as
// always (printed, never recorded: the supervisor records). When it does not run (a stop, a
// crash, a restart of the machine, a port Windows took), `report` brings the pilot's own node up
// for the reading and down again: the build the folder names as current (its yanki.exe, its web
// folder, the pilot's instance and database, the node folder the supervisor's node uses; the node
// never migrates, `MigrateOnStartup=false`), on 127.0.0.1 and a port of its own outside Windows'
// dynamic and excluded ranges. It starts no browser and no seat, writes nothing to pilot.json and
// nothing to the journal (it is not the pilot running), and leaves the instance stopped, as `stop`
// does. While it reads it holds state/reading.json; resume, stop, switch and remove refuse while
// that process lives. A row read that way is kept by the supervisor's own rules (record.ts): not
// before the day ended 90 min ago (provisional until then); a failed first reading within 6 h of
// the day's end waits as first-reading-<day>.json; otherwise recorded, marked `readBy: 'report'`,
// unless a row for the day is already there (a recorded row is shown, never overwritten). The raw
// answers are read into a folder of their own and move to evidence/raw/<day> only with a reading
// that is kept.
//
// This module starts no browser and imports nothing that does: the checkout's main.ts runs it from
// source, so a week's folder whose published rig is older reads its rows with this code.
import {
  existsSync,
  mkdirSync,
  readdirSync,
  readFileSync,
  renameSync,
  rmSync,
  writeFileSync,
} from 'node:fs';
import { join } from 'node:path';
import { killNode, readState } from '../../../apps/web/e2e/rig/run-state.ts';
import { startNode } from '../../../apps/web/e2e/rig/server.ts';
import { tableOf } from './evidence.ts';
import type { DayRow } from './evidence.ts';
import { Journal } from './journal.ts';
import { readJson, readPilot, readSecret, utcDay, writeJson } from './layout.ts';
import type { Paths, PilotState } from './layout.ts';
import { imageOf, isElevated, startInstance, stopInstance } from './machine.ts';
import { choosePort } from './ports.ts';
import {
  DAY_REREAD_MS,
  DAY_SETTLE_MS,
  dayEnd,
  evidenceFor,
  pendingReading,
  readDays,
  readingLock,
  recordDay,
  refuseWhileReading,
  runningSupervisor,
} from './record.ts';

const UNREAD = 'the loss-audit report could not be read';

/** Whether `report --day` will start the node (then it runs outside: it starts the instance). */
export async function reportNeedsNode(p: Paths, day: string): Promise<boolean> {
  if ((await runningSupervisor(p)) !== null) return false;
  return !readDays(p).some((row) => row.day === day);
}

function show(row: DayRow, say: (line: string) => void): void {
  say(tableOf([row]).trimEnd());
  for (const person of row.people)
    say(
      `  ${person.role.padEnd(6)} ${String(person.ordinal).padStart(2)} ${person.name.padEnd(22)} ${person.signedIn ? 'open' : 'not open'}  rows ${String(person.rows)}  audits ${String(person.auditsCompleted)}  mismatches ${String(person.mismatches)}  failed ${String(person.failedOperations)}  ${person.covered ? 'covered' : 'NOT COVERED'}`,
    );
}

export async function reportDay(
  p: Paths,
  day: string,
  say: (line: string) => void,
  allowElevated = false,
  now: () => number = Date.now,
): Promise<void> {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(day)) throw new Error(`--day takes YYYY-MM-DD, not "${day}"`);
  const pilot = readPilot(p);
  const final = day < utcDay(new Date(now()));
  const journal = new Journal(p.journal);
  if ((await runningSupervisor(p)) !== null) {
    const row = await evidenceFor(p, pilot, journal, readSecret(p), day, false);
    show({ ...row, final }, say);
    say('read from the running pilot; not recorded (the supervisor records each finished day)');
    return;
  }
  const recorded = readDays(p).find((row) => row.day === day);
  if (recorded !== undefined) {
    show(recorded, say);
    say(
      `the row recorded ${recorded.readBy === 'report' ? 'by report after the run had ended' : 'by the supervisor'} at ${recorded.readAt} (evidence/days.jsonl); nothing was read again`,
    );
    return;
  }

  // The raw answers wait here until the reading is kept (then they move to evidence/raw/<day>).
  const aside = join(p.evidence, `reading-${String(process.pid)}`);
  try {
    const row = await readWithOwnNode(p, pilot, journal, day, final, aside, say, allowElevated);
    if ((await runningSupervisor(p)) !== null) {
      show(row, say);
      say('a supervisor started meanwhile: not recorded (it records the day by its own rules)');
      return;
    }
    keepReading(p, day, row, aside, say, now());
  } finally {
    rmSync(aside, { recursive: true, force: true });
  }
}

const at = (ms: number) => `${new Date(ms).toISOString().slice(0, 16)}Z`;

/** The supervisor's rules (supervisor.ts, #evidence) for a reading `report` made itself: keep, wait or show. */
export function keepReading(
  p: Paths,
  day: string,
  row: DayRow,
  aside: string,
  say: (line: string) => void,
  now: number,
): void {
  const end = dayEnd(day);
  if (now < end) {
    show(row, say);
    say(
      `the day is not over: the row is provisional and not recorded (a reading from ${at(end + DAY_SETTLE_MS)} on is kept)`,
    );
    return;
  }
  if (now < end + DAY_SETTLE_MS) {
    show(row, say);
    say(
      `the day ended, but its last audits may still arrive until ${at(end + DAY_SETTLE_MS)}: the row is provisional and not recorded (run report again from then)`,
    );
    return;
  }
  if (row.reasons.some((reason) => reason.startsWith(UNREAD))) {
    show(row, say);
    say('the report could not be read: nothing recorded (run report again)');
    return;
  }
  if (readDays(p).some((each) => each.day === day)) {
    show(row, say);
    say('a row for the day was recorded meanwhile: not recorded (that row stands)');
    return;
  }
  const pending = pendingReading(p, day);
  const first = readJson<DayRow>(pending);
  if (first !== null && now < end + DAY_REREAD_MS) {
    show(row, say);
    say(
      `a failed first reading (${first.readAt}) waits in evidence/first-reading-${day}.json; the second reading counts from ${at(end + DAY_REREAD_MS)}: this row is provisional and not recorded (run report again from then)`,
    );
    return;
  }
  if (row.verdict === 'failed' && first === null && now < end + DAY_REREAD_MS) {
    keepRaw(p, day, aside);
    writeJson(pending, { ...row, readBy: 'report' });
    show(row, say);
    say(
      `the first reading failed: kept as evidence/first-reading-${day}.json (raw answers in evidence/raw/${day}), not recorded; as the supervisor does, the day is read once more and that reading is recorded: run report again from ${at(end + DAY_REREAD_MS)}`,
    );
    return;
  }
  const kept: DayRow = {
    ...row,
    readBy: 'report',
    ...(first === null
      ? {}
      : { reread: { firstReadAt: first.readAt, firstReasons: first.reasons } }),
  };
  keepRaw(p, day, aside);
  recordDay(p, null, kept);
  rmSync(pending, { force: true });
  show(kept, say);
  say(
    `recorded in evidence/days.jsonl and evidence/table.md, marked as read by report after the run had ended; the raw answers are in evidence/raw/${day}`,
  );
}

/** Moves this reading's raw answers into evidence/raw/<day> (next to any earlier reading's). */
function keepRaw(p: Paths, day: string, aside: string): void {
  const from = join(aside, day);
  if (!existsSync(from)) return;
  const to = join(p.raw, day);
  mkdirSync(to, { recursive: true });
  for (const name of readdirSync(from)) renameSync(join(from, name), join(to, name));
}

async function readWithOwnNode(
  p: Paths,
  pilot: PilotState,
  journal: Journal,
  day: string,
  final: boolean,
  aside: string,
  say: (line: string) => void,
  allowElevated: boolean,
): Promise<DayRow> {
  const build = p.build(pilot.currentBuild);
  const program = join(build, 'server', 'yanki.exe');
  if (!existsSync(program))
    throw new Error(`the current build ${pilot.currentBuild} has no yanki.exe`);
  if (!allowElevated && (await isElevated()))
    throw new Error(
      'this process is elevated and the pilot node does not run elevated: run report from an ordinary terminal (or add --allow-elevated)',
    );
  await refuseWhileReading(p, 'report');
  const stateFile = join(p.node, 'state.json');
  const stateText = existsSync(stateFile) ? readFileSync(stateFile, 'utf8') : null;
  const before = readState(p.node);
  const leftover = before?.nodePid;
  if (leftover !== undefined && (await imageOf(leftover))?.toLowerCase() === 'yanki.exe')
    throw new Error(
      `a node of this pilot still runs (pid ${String(leftover)}) although no supervisor does: run stop first`,
    );
  const { port, why } = await choosePort();
  say(
    `no supervisor runs: the pilot's node (build ${pilot.currentBuild}) comes up for this reading on 127.0.0.1:${String(port)}, ${why}; the pilot's own address stays 127.0.0.1:${String(pilot.port)}`,
  );
  // Held while the node runs: resume, stop, switch and remove refuse meanwhile.
  writeJson(readingLock(p), { pid: process.pid, at: new Date().toISOString() });
  let ours: number | undefined;
  try {
    await startInstance(pilot.instance);
    // startNode files the child's pid in the node folder's state before its first await, so it
    // is there as soon as the call returns its promise: this reading kills that pid and no other.
    const starting = startNode({
      runDir: p.node,
      instance: pilot.instance,
      database: pilot.database,
      port,
      webDir: join(build, 'server', 'web'),
      program,
    });
    const filed = readState(p.node)?.nodePid;
    // A spawn that failed filed nothing: the pid there is still the earlier run's, not ours.
    ours = filed === leftover ? undefined : filed;
    await starting;
    return await evidenceFor(
      p,
      pilot,
      journal,
      readSecret(p),
      day,
      final,
      `http://127.0.0.1:${String(port)}`,
      aside,
    );
  } finally {
    await killNode(ours);
    if ((await runningSupervisor(p)) === null) {
      // The node folder's state says again what it said before; the instance is stopped again.
      if (stateText === null) rmSync(stateFile, { force: true });
      else writeFileSync(stateFile, stateText);
      await stopInstance(pilot.instance);
      say('the reading node is stopped and the instance stopped again');
    } else {
      say(
        "the reading node is stopped; a supervisor started meanwhile: its node's state and the instance are left to it",
      );
    }
    rmSync(readingLock(p), { force: true });
  }
}
