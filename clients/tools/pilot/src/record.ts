// The day rows on disk (evidence/days.jsonl, evidence/table.md, evidence/raw/<day>) and the one
// way a row is read: the supervisor at 01:30 UTC, `status` and `report` all call `evidenceFor`.
// Nothing here starts a browser, so `report` can use it from the checkout (main.ts).
import { appendFileSync, existsSync, readFileSync, writeFileSync } from 'node:fs';
import { judgeDay, tableOf } from './evidence.ts';
import type { DayRow } from './evidence.ts';
import type { Journal, JournalEvent } from './journal.ts';
import { readJson } from './layout.ts';
import type { Paths, PilotState, SupervisorState } from './layout.ts';
import { imageOf } from './machine.ts';
import { readDayReport } from './report.ts';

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
 * Reads and judges one day (`final` keeps the raw answers); recording is the caller's. `baseUrl`
 * is the pilot's own address unless `report` brought the node up elsewhere for the reading.
 */
export async function evidenceFor(
  p: Paths,
  pilot: PilotState,
  journal: Journal,
  secret: string,
  day: string,
  final: boolean,
  baseUrl = `http://127.0.0.1:${String(pilot.port)}`,
): Promise<DayRow> {
  let report: Awaited<ReturnType<typeof readDayReport>> | { error: string };
  try {
    report = await readDayReport(baseUrl, secret, day, final ? p.raw : undefined);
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

/** The supervisor of the work folder, if one is running (its pid is alive and still node.exe). */
export async function runningSupervisor(p: Paths): Promise<SupervisorState | null> {
  const state = readJson<SupervisorState>(p.supervisorFile);
  if (state === null || state.stoppedAt !== undefined) return null;
  const image = await imageOf(state.pid);
  return image !== null && image.toLowerCase() === 'node.exe' ? state : null;
}
