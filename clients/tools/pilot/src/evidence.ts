// The day's row of the pilot record (docs/m3-plan.md §1.3 line 8, P21 (d), docs/pilot.md §6.2):
// read from the product's loss-audit report the way an administrator reads it, judged against
// who the rig had open that day. The judgement leans the uncomfortable way on purpose: a client
// that was open and has no row, a row without a completed audit, a mismatch, a send the user left
// failed, a report that could not be read or that says the audit was off: each fails the day, in
// words. Nothing here retries, smooths or drops a row.
import { homedir, hostname } from 'node:os';
import type { JournalEvent } from './journal.ts';
import type { PilotPerson } from './layout.ts';

/** One row of `GET /api/v1/admin/loss-audit` (numbers may come as strings, int64 on the wire). */
export interface ReportRow {
  readonly sessionId: string;
  readonly userId: string;
  readonly platform?: string;
  readonly firstSeenAt?: string;
  readonly lastSeenAtLeast?: string;
  readonly requests: number | string;
  readonly auditsCompleted: number | string;
  readonly conversationsChecked: number | string;
  readonly mismatches: number | string;
  readonly failedOperations: number | string;
  readonly complete: boolean;
  readonly appVersion?: string | null;
  readonly lastCompletedAt?: string | null;
}

/** Every page of one day, as read. */
export interface DayReport {
  readonly enabled: boolean;
  readonly rows: readonly ReportRow[];
}

export interface DayInput {
  readonly day: string;
  /** When the report was read (ISO). */
  readonly readAt: string;
  /** The day is over (the row is final) or still running (provisional). */
  readonly final: boolean;
  /** The clients and seats the pilot is made of. */
  readonly people: readonly PilotPerson[];
  /** The day's journal. */
  readonly events: readonly JournalEvent[];
  /** The report, or why it could not be read. */
  readonly report: DayReport | { readonly error: string };
  /** The pilot's first UTC day: its row is the baseline (no traffic of the pilot before it). */
  readonly firstDay?: string;
  /** The work folder: a path under it is written relative to it, any other path is left out. */
  readonly work?: string;
}

export interface PersonDay {
  readonly ordinal: number;
  readonly name: string;
  readonly role: string;
  /** The rig had the app open that day (journal), or the report has a row for the person. */
  readonly signedIn: boolean;
  readonly rows: number;
  readonly auditsCompleted: number;
  readonly mismatches: number;
  readonly failedOperations: number;
  readonly covered: boolean;
}

export interface DayRow {
  readonly day: string;
  /**
   * The UTC day whose traffic this row judges. The product audits each session once per UTC
   * day, comparing what changed since its last audit: day D's audits (00:05-01:05 UTC for open
   * tabs) check the state D-1's traffic left. The pilot's first day is the baseline (null).
   */
  readonly coversTrafficOf: string | null;
  /**
   * Sends the people met in a permanent failure that day ("Gönderilemedi" first seen on a row),
   * resolved ones included (rig journal: the web app files no operation_failed report). Shown,
   * never failing the day by itself.
   */
  readonly failuresMet: number;
  /**
   * Set when the row was read by the `report` command after the run had ended (the supervisor was
   * not running; `report` brought the pilot's node up on a port of its own for the reading).
   */
  readonly readBy?: 'report';
  /** Set when a failed first reading was read again before the row stood (its first reasons). */
  readonly reread?: { readonly firstReadAt: string; readonly firstReasons: readonly string[] };
  readonly readAt: string;
  readonly final: boolean;
  readonly verdict: 'clean' | 'failed';
  /** Plain words, one per reason the day failed; empty when clean. */
  readonly reasons: readonly string[];
  readonly enabled: boolean | null;
  readonly expected: number;
  readonly signedIn: number;
  readonly covered: number;
  readonly auditsCompleted: number;
  readonly mismatches: number;
  readonly failedOperations: number;
  /** Rows of sessions that are none of the pilot's people (judged all the same). */
  readonly otherRows: number;
  readonly interruptions: readonly string[];
  readonly builds: readonly string[];
  readonly people: readonly PersonDay[];
}

function count(value: number | string | undefined): number {
  const parsed = Number(value ?? 0);
  return Number.isFinite(parsed) ? parsed : Number.NaN;
}

/** A journal field as text. */
function text(value: unknown): string {
  return typeof value === 'string' || typeof value === 'number'
    ? String(value)
    : JSON.stringify(value);
}

/** The names of this machine and its user (a LocalDB error names the server `<machine>\LOCALDB#…`). */
export function machineNames(): string[] {
  const names = [
    hostname(),
    process.env.COMPUTERNAME,
    process.env.USERDOMAIN,
    process.env.USERNAME,
  ].filter(
    (name): name is string =>
      name !== undefined && name.length >= 3 && !OWN_WORDS.has(name.toLowerCase()),
  );
  return [...new Set(names.map((name) => name.toLowerCase()))];
}

/**
 * Words of the tool's own texts (roles, reasons, LocalDB's names): a machine or an account with
 * such a generic name is not replaced, or it would garble a row's reasons.
 */
const OWN_WORDS = new Set([
  'admin',
  'administrator',
  'client',
  'clients',
  'seat',
  'seats',
  'node',
  'pilot',
  'person',
  'people',
  'server',
  'session',
  'user',
  'users',
  'yanki',
  'local',
  'localdb',
  'system',
]);

/** This user's own folders, longest first (LocalDB's instances live under the local one). */
export function homeFolders(): string[] {
  const folders = [
    process.env.LOCALAPPDATA,
    process.env.APPDATA,
    process.env.USERPROFILE,
    homedir(),
  ].filter((folder): folder is string => folder !== undefined && folder.length > 3);
  return [...new Set(folders)].sort((a, b) => b.length - a.length);
}

const escapeRegExp = (text: string) => text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

/** `folder` as a pattern source matching it with either slash, or null for an empty folder. */
function folderSource(folder: string): string | null {
  const parts = folder.split(/[\\/]+/).filter((part) => part !== '');
  return parts.length === 0 ? null : parts.map(escapeRegExp).join('[\\\\/]+');
}

/**
 * Text for a row that goes into a public document: a path under the work folder is written
 * relative to it (`{work}\node\logs`), any other absolute path of this machine is left out (a path
 * under the user's own folders whole, also where a folder name holds a space), and so is the
 * machine's or its user's name (`{machine}`).
 */
export function withoutMachinePaths(
  text: string,
  work?: string,
  names: readonly string[] = machineNames(),
  homes: readonly string[] = homeFolders(),
): string {
  let out = text;
  const workSource = folderSource(work ?? '');
  if (workSource !== null) out = out.replace(new RegExp(workSource, 'gi'), '{work}');
  // The rest of a path: a space continues it when the next word still holds a slash
  // (`C:\Program Files\x`); a colon ends it (`C:\x.txt: denied`).
  const rest = String.raw`(?:[^\s;,'"()|:]|\s+(?=[^\s;,'"()|:]*[\\/]))*`;
  // The user's own folders are matched whole first: a profile named after a person may hold a
  // space before any slash.
  for (const home of homes) {
    const source = folderSource(home);
    if (source !== null) out = out.replace(new RegExp(source + rest, 'gi'), '{a path}');
  }
  // Drive paths (C:\..., C:/...) and UNC paths (\\server\share...).
  out = out.replace(new RegExp(String.raw`(?:\b[A-Za-z]:[\\/]|\\\\)` + rest, 'g'), '{a path}');
  for (const name of names)
    out = out.replace(new RegExp(`(?<![\\w-])${escapeRegExp(name)}(?![\\w-])`, 'gi'), '{machine}');
  return out;
}

/** What the journal says about interruptions that day, one line each (no machine path). */
export function interruptionsOf(events: readonly JournalEvent[], work?: string): string[] {
  const lines: string[] = [];
  for (const event of events) {
    const time = event.at.slice(11, 16);
    if (event.kind === 'supervisor-stop')
      lines.push(`${time} stopped (${text(event.reason ?? 'stop command')})`);
    else if (event.kind === 'supervisor-start')
      lines.push(`${time} started (build ${text(event.build)})`);
    else if (event.kind === 'supervisor-lost')
      lines.push(
        event.foundAt === undefined
          ? `${time} found the previous run gone without a stop (last sign of life ${text(event.lastAlive ?? 'unknown')})`
          : `${time} the run ended without a stop (its last sign of life; found by a resume at ${text(event.foundAt)})`,
      );
    else if (event.kind === 'problem')
      lines.push(`${time} a problem took the pilot down: ${text(event.message ?? '')}`);
    else if (event.kind === 'seat-restored')
      lines.push(
        `${time} seat ${text(event.ordinal)} had been offline ${text(event.minutes)} min; the supervisor gave its network back`,
      );
    else if (event.kind === 'node-exit' && event.expected !== true)
      lines.push(`${time} the node ended unexpectedly (exit ${text(event.code)})`);
    else if (event.kind === 'pause') lines.push(`${time} paused: ${text(event.reason ?? '')}`);
    else if (event.kind === 'unpause') lines.push(`${time} resumed after the pause`);
    else if (event.kind === 'upgrade')
      lines.push(`${time} upgraded ${text(event.from)} -> ${text(event.to)}`);
  }
  return lines.map((line) => withoutMachinePaths(line, work));
}

/** The builds that ran that day (each node start, and the one running when the day began). */
export function buildsOf(events: readonly JournalEvent[], runningAtStart?: string): string[] {
  const builds = new Set<string>();
  if (runningAtStart !== undefined) builds.add(runningAtStart);
  for (const event of events)
    if (event.kind === 'node-start' && typeof event.build === 'string') builds.add(event.build);
  return [...builds];
}

export function judgeDay(input: DayInput, runningAtStart?: string): DayRow {
  const reasons: string[] = [];
  const watched = input.people.filter((person) => person.role !== 'admin');
  const openInJournal = new Set<number>();
  for (const event of input.events)
    if ((event.kind === 'open' || event.kind === 'alive') && typeof event.ordinal === 'number')
      openInJournal.add(event.ordinal);

  let enabled: boolean | null = null;
  let rows: readonly ReportRow[] = [];
  if ('error' in input.report) {
    reasons.push(`the loss-audit report could not be read: ${input.report.error}`);
  } else {
    enabled = input.report.enabled;
    rows = input.report.rows;
    if (!enabled) reasons.push('the report says the loss audit was off on the node');
  }

  const bySession = new Map<string, PilotPerson>();
  const byUser = new Map<string, PilotPerson>();
  for (const person of watched) {
    if (person.sessionId !== undefined) bySession.set(person.sessionId, person);
    if (person.userId !== undefined) byUser.set(person.userId, person);
  }

  const people: PersonDay[] = watched.map((person) => {
    const own = rows.filter(
      (row) =>
        (person.sessionId !== undefined && row.sessionId === person.sessionId) ||
        (person.userId !== undefined && row.userId === person.userId),
    );
    const audits = own.reduce((sum, row) => sum + count(row.auditsCompleted), 0);
    const mismatches = own.reduce((sum, row) => sum + count(row.mismatches), 0);
    const failed = own.reduce((sum, row) => sum + count(row.failedOperations), 0);
    const signedIn = openInJournal.has(person.ordinal) || own.length > 0;
    const everyRowComplete = own.every(
      (row) =>
        row.complete &&
        count(row.auditsCompleted) > 0 &&
        count(row.mismatches) === 0 &&
        count(row.failedOperations) === 0,
    );
    const covered = signedIn && own.length > 0 && everyRowComplete;
    const who = `${person.role} ${String(person.ordinal)} (${person.name})`;
    if (!signedIn) {
      reasons.push(`${who} did not run that day`);
    } else if (own.length === 0) {
      reasons.push(`${who} had the app open but the report has no row for it`);
    } else {
      if (!(audits > 0)) reasons.push(`${who} completed no audit`);
      if (mismatches !== 0) reasons.push(`${who}: ${String(mismatches)} mismatch(es)`);
      if (failed !== 0) reasons.push(`${who}: ${String(failed)} send(s) left failed`);
      if (
        audits > 0 &&
        mismatches === 0 &&
        failed === 0 &&
        own.some((row) => !row.complete || count(row.auditsCompleted) === 0)
      )
        reasons.push(`${who}: a session row without a completed audit`);
    }
    return {
      ordinal: person.ordinal,
      name: person.name,
      role: person.role,
      signedIn,
      rows: own.length,
      auditsCompleted: audits,
      mismatches,
      failedOperations: failed,
      covered,
    };
  });

  const others = rows.filter((row) => !bySession.has(row.sessionId) && !byUser.has(row.userId));
  for (const row of others) {
    const bad =
      !row.complete ||
      !(count(row.auditsCompleted) > 0) ||
      count(row.mismatches) !== 0 ||
      count(row.failedOperations) !== 0;
    if (bad)
      reasons.push(
        `another session (${row.sessionId}) is not clean: audits ${String(row.auditsCompleted)}, mismatches ${String(row.mismatches)}, failed ${String(row.failedOperations)}`,
      );
  }

  // A day the pilot did not run at all says so once, not once per client.
  if (input.events.length === 0 && rows.length === 0 && !('error' in input.report)) {
    reasons.splice(0, reasons.length, 'the pilot did not run that day');
  }

  const sum = (pick: (row: ReportRow) => number | string) =>
    rows.reduce((total, row) => total + count(pick(row)), 0);
  const previous = new Date(Date.parse(`${input.day}T00:00:00Z`) - 24 * 3600_000)
    .toISOString()
    .slice(0, 10);
  return {
    day: input.day,
    coversTrafficOf: input.firstDay !== undefined && input.day <= input.firstDay ? null : previous,
    failuresMet: input.events.filter((event) => event.kind === 'failed-send-seen').length,
    readAt: input.readAt,
    final: input.final,
    verdict: reasons.length === 0 ? 'clean' : 'failed',
    reasons: reasons.map((reason) => withoutMachinePaths(reason, input.work)),
    enabled,
    expected: watched.length,
    signedIn: people.filter((person) => person.signedIn).length,
    covered: people.filter((person) => person.covered).length,
    auditsCompleted: sum((row) => row.auditsCompleted),
    mismatches: sum((row) => row.mismatches),
    failedOperations: sum((row) => row.failedOperations),
    otherRows: others.length,
    interruptions: interruptionsOf(input.events, input.work),
    builds: buildsOf(input.events, runningAtStart),
    people,
  };
}

function reasonsOf(row: DayRow): string {
  const reread =
    row.reread === undefined
      ? []
      : [
          `yeniden okundu; ilk okuma ${row.reread.firstReadAt}: ${row.reread.firstReasons.join('; ') || '-'}`,
        ];
  const byHand =
    row.readBy === 'report'
      ? [`koşu bittikten sonra \`report\` ile okundu (${row.readAt}), gözetmen yazmadı`]
      : [];
  return [...row.reasons, ...reread, ...byHand].join('; ');
}

/** The record's table (docs/m3-pilot.md), one line per day. */
export function tableOf(rows: readonly DayRow[]): string {
  const header =
    '| Gün (UTC) | Kapsadığı trafik | Sonuç | Oturum açan / beklenen | Kapsanan | Tamamlanan denetim | Uyuşmazlık | Çözülmemiş işlem hatası | Karşılaşılan kalıcı hata (çözülenler dahil) | Kesintiler | Derleme | Neden |\n' +
    '|---|---|---|---|---|---|---|---|---|---|---|---|\n';
  const cell = (text: string) => text.replaceAll('|', '/').replaceAll('\n', ' ');
  return (
    header +
    rows
      .map(
        (row) =>
          `| ${row.day}${row.final ? '' : ' (sürüyor)'} | ${row.coversTrafficOf ?? 'taban (yok)'} | ${row.verdict === 'clean' ? 'temiz' : '**başarısız**'} | ${String(row.signedIn)} / ${String(row.expected)} | ${String(row.covered)} | ${String(row.auditsCompleted)} | ${String(row.mismatches)} | ${String(row.failedOperations)} | ${String(row.failuresMet)} | ${cell(row.interruptions.join('; ') || '-')} | ${cell(row.builds.join(', ') || '-')} | ${cell(reasonsOf(row) || '-')} |`,
      )
      .join('\n') +
    '\n'
  );
}
