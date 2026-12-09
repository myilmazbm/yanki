// The day rows on disk (evidence/days.jsonl, evidence/table.md, evidence/raw/<day>) and the one
// way a row is read: the supervisor at 01:30 UTC, `status` and `report` all call `evidenceFor`.
// Nothing here starts a browser, so `report` can use it from the checkout (main.ts).
import { appendFileSync, existsSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { judgeDay, tableOf } from './evidence.ts';
import type { DayRow } from './evidence.ts';
import type { Journal, JournalEvent } from './journal.ts';
import { readJson } from './layout.ts';
import type { Paths, PilotState, SupervisorState } from './layout.ts';
import { imageOf } from './machine.ts';
import { readDayReport } from './report.ts';

/** A day's row is read this long after the UTC day ended (its open tabs' last audits are in). */
export const DAY_SETTLE_MS = 90 * 60_000;
/**
 * A first reading that fails is read once more this long after the day ended before it stands: an
 * open tab's audit starts by 01:05 UTC and a report that did not reach the server is retried for
 * up to 30 min at a time, so a late completion can come after the first reading.
 */
export const DAY_REREAD_MS = 6 * 3600_000;

/** The end of the UTC day `day` (ms). */
export function dayEnd(day: string): number {
  return Date.parse(`${day}T00:00:00Z`) + 24 * 3600_000;
}

/** Where a day's failed first reading waits for the second (`evidence/first-reading-<day>.json`). */
export function pendingReading(p: Paths, day: string): string {
  return join(p.evidence, `first-reading-${day}.json`);
}

export function readDays(p: Paths): DayRow[] {
  if (!existsSync(p.days)) return [];
  return readFileSync(p.days, 'utf8')
    .split('\n')
    .filter((line) => line.trim() !== '')
    .map((line) => JSON.parse(line) as DayRow);
}

/** The build that was running when `day` began: the last node start of an earlier day. */
export function buildAtStartOf(journal: Journal, day: string): string | undefined {
  const earlier = journal.days().filter((each) => each < day);
  for (const each of earlier.reverse()) {
    const starts = journal.read(each).filter((event) => event.kind === 'node-start');
    const last = starts.at(-1);
    if (last !== undefined) {
      const ended = journal
        .read(each)
        .some((event) => event.kind === 'supervisor-stop' && event.at > last.at);
      return ended ? undefined : String(last.build);
    }
  }
  return undefined;
}

/** Every calendar day from `first` to the day before `today` (UTC), in order. */
export function daysBetween(first: string, today: string): string[] {
  const days: string[] = [];
  for (let at = Date.parse(`${first}T00:00:00Z`); ; at += 24 * 3600_000) {
    const day = new Date(at).toISOString().slice(0, 10);
    if (day >= today) return days;
    days.push(day);
  }
}

/**
 * Reads and judges one day (`final` keeps the raw answers, in `rawRoot`/<day>); recording is the
 * caller's. `baseUrl` is the pilot's own address unless `report` brought the node up elsewhere for
 * the reading; `report` also keeps the raw answers aside until it knows it keeps the reading.
 */
export async function evidenceFor(
  p: Paths,
  pilot: PilotState,
  journal: Journal,
  secret: string,
  day: string,
  final: boolean,
  baseUrl = `http://127.0.0.1:${String(pilot.port)}`,
  rawRoot = p.raw,
): Promise<DayRow> {
  let report: Awaited<ReturnType<typeof readDayReport>> | { error: string };
  try {
    report = await readDayReport(baseUrl, secret, day, final ? rawRoot : undefined);
  } catch (error) {
    report = { error: error instanceof Error ? error.message : String(error) };
  }
  const events: JournalEvent[] = journal.read(day);
  const firstDay = journal.days()[0];
  const row = judgeDay(
    {
      day,
      readAt: new Date().toISOString(),
      final,
      people: pilot.people,
      events,
      report,
      work: p.work,
      ...(firstDay === undefined ? {} : { firstDay }),
    },
    buildAtStartOf(journal, day),
  );
  return row;
}

/**
 * Appends the row to days.jsonl and rewrites table.md. The supervisor also files an `evidence`
 * event in the journal; `report` passes no journal (a reading after the run is not the run).
 */
export function recordDay(p: Paths, journal: Journal | null, row: DayRow): void {
  appendFileSync(p.days, `${JSON.stringify(row)}\n`);
  writeFileSync(p.table, tableOf(readDays(p)));
  journal?.write('evidence', { day: row.day, verdict: row.verdict, reasons: row.reasons.length });
}

/** The lock a `report` holds while the pilot's node runs for its reading (state/reading.json). */
export function readingLock(p: Paths): string {
  return join(p.state, 'reading.json');
}

/** The `report` process reading with the pilot's node now, if any (its pid is alive and node.exe). */
export async function runningReading(p: Paths): Promise<number | null> {
  const lock = readJson<{ pid: number }>(readingLock(p));
  if (lock === null || typeof lock.pid !== 'number' || lock.pid === process.pid) return null;
  const image = await imageOf(lock.pid);
  return image !== null && image.toLowerCase() === 'node.exe' ? lock.pid : null;
}

/**
 * Refuses a command that starts, stops or removes the pilot while a `report` reads with the
 * pilot's node: the two would end each other's node and instance.
 */
export async function refuseWhileReading(p: Paths, command: string): Promise<void> {
  const pid = await runningReading(p);
  if (pid !== null)
    throw new Error(
      `report (pid ${String(pid)}) is reading a day's row with the pilot's node right now: run ${command} again when it has ended (within two minutes or so)`,
    );
}

/** The supervisor of the work folder, if one is running (its pid is alive and still node.exe). */
export async function runningSupervisor(p: Paths): Promise<SupervisorState | null> {
  const state = readJson<SupervisorState>(p.supervisorFile);
  if (state === null || state.stoppedAt !== undefined) return null;
  const image = await imageOf(state.pid);
  return image !== null && image.toLowerCase() === 'node.exe' ? state : null;
}
