// `report --day D`: one day's row, read now. While the supervisor runs, from the pilot's node as
// always (printed, never recorded: the supervisor records). When it does not run (a stop, a
// crash, a restart of the machine, a port Windows took), `report` brings the pilot's own node up
// for the reading and down again: the build the folder names as current (its yanki.exe, its web
// folder, the pilot's instance and database, the node folder the supervisor's node uses; the node
// never migrates, `MigrateOnStartup=false`), on 127.0.0.1 and a port of its own outside Windows'
// dynamic and excluded ranges. It starts no browser and no seat, writes nothing to pilot.json and
// nothing to the journal (it is not the pilot running), and leaves the instance stopped, as `stop`
// does. A finished day's row read that way is recorded, marked `readBy: 'report'`, unless a row
// for the day is already there (a recorded row is shown, never overwritten).
//
// This module starts no browser and imports nothing that does: the checkout's main.ts runs it from
// source, so a week's folder whose published rig is older reads its rows with this code.
import { existsSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { killNode, readState } from '../../../apps/web/e2e/rig/run-state.ts';
import { startNode } from '../../../apps/web/e2e/rig/server.ts';
import { tableOf } from './evidence.ts';
import type { DayRow } from './evidence.ts';
import { Journal } from './journal.ts';
import { readJson, readPilot, readSecret, utcDay } from './layout.ts';
import type { Paths, PilotState } from './layout.ts';
import { imageOf, isElevated, startInstance, stopInstance } from './machine.ts';
import { choosePort } from './ports.ts';
import { evidenceFor, readDays, recordDay, runningSupervisor } from './record.ts';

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
): Promise<void> {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(day)) throw new Error(`--day takes YYYY-MM-DD, not "${day}"`);
  const pilot = readPilot(p);
  const final = day < utcDay(new Date());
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

  const row = await readWithOwnNode(p, pilot, journal, day, final, say, allowElevated);
  if (!final) {
    show(row, say);
    say('the day is not over: the row is provisional and not recorded');
    return;
  }
  if (row.reasons.some((reason) => reason.startsWith(UNREAD))) {
    show(row, say);
    say('the report could not be read: nothing recorded (run report again)');
    return;
  }
  if ((await runningSupervisor(p)) !== null || readDays(p).some((each) => each.day === day)) {
    show(row, say);
    say('a supervisor started meanwhile: not recorded (its own row stands)');
    return;
  }
  const pending = join(p.evidence, `first-reading-${day}.json`);
  const first = readJson<DayRow>(pending);
  const kept: DayRow = {
    ...row,
    readBy: 'report',
    ...(first === null
      ? {}
      : { reread: { firstReadAt: first.readAt, firstReasons: first.reasons } }),
  };
  recordDay(p, null, kept);
  rmSync(pending, { force: true });
  show(kept, say);
  say(
    `recorded in evidence/days.jsonl and evidence/table.md, marked as read by report after the run had ended; the raw answers are in evidence/raw/${day}`,
  );
}

async function readWithOwnNode(
  p: Paths,
  pilot: PilotState,
  journal: Journal,
  day: string,
  final: boolean,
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
  await startInstance(pilot.instance);
  try {
    await startNode({
      runDir: p.node,
      instance: pilot.instance,
      database: pilot.database,
      port,
      webDir: join(build, 'server', 'web'),
      program,
    });
    return await evidenceFor(
      p,
      pilot,
      journal,
      readSecret(p),
      day,
      final,
      `http://127.0.0.1:${String(port)}`,
    );
  } finally {
    // startNode files the node's pid in the node folder's state before it waits: a node that never
    // became ready is found and ended too. Then the state says again what it said before.
    await killNode(readState(p.node)?.nodePid);
    if (stateText === null) rmSync(stateFile, { force: true });
    else writeFileSync(stateFile, stateText);
    await stopInstance(pilot.instance);
    say('the reading node is stopped and the instance stopped again');
  }
}
