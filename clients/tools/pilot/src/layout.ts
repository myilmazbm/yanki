// The pilot's work folder: everything a pilot owns lives under it (outside the checkout), and
// nothing of it is written anywhere else except its LocalDB instance's own folder, which
// `sqllocaldb` keeps under the user's local application data and `remove` deletes.
//
//   pilot.mjs               the launcher: runs the current build's rig (every command but publishing)
//   state/pilot.json        what `init` decided (port, instance, people) and the current build
//   state/supervisor.json   the running supervisor (pid, ports, options), rewritten every minute
//   state/control.token     the control endpoint's token (stop, status)
//   secret/run-secret       the secret the seeded sessions derive from (readable by the user only)
//   builds/<id>/            a published build: server/ (yanki.exe, web/), seed/, pilot/ (this rig)
//   db/                     the database files
//   node/                   the node's data, logs and search index
//   profiles/<ordinal>/     the browser profile of each person
//   journal/<day>.jsonl     what happened, one event per line, by UTC day
//   evidence/               the daily rows (days.jsonl, table.md) and the raw report answers (raw/)
import { existsSync, readFileSync, renameSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';

/** The variable that names the work folder when no `--work` is given. */
export const WORK_VARIABLE = 'YANKIPILOT_WORK';

export function workFolder(given: string | undefined): string {
  const chosen = given ?? process.env[WORK_VARIABLE];
  if (chosen === undefined || chosen === '')
    throw new Error(`No work folder: pass --work <folder> or set ${WORK_VARIABLE}.`);
  return resolve(chosen);
}

export function paths(work: string) {
  return {
    work,
    launcher: join(work, 'pilot.mjs'),
    state: join(work, 'state'),
    pilotFile: join(work, 'state', 'pilot.json'),
    supervisorFile: join(work, 'state', 'supervisor.json'),
    controlToken: join(work, 'state', 'control.token'),
    supervisorLog: join(work, 'state', 'supervisor.log'),
    secretDir: join(work, 'secret'),
    secret: join(work, 'secret', 'run-secret'),
    builds: join(work, 'builds'),
    build: (id: string) => join(work, 'builds', id),
    db: join(work, 'db'),
    node: join(work, 'node'),
    profiles: join(work, 'profiles'),
    profile: (ordinal: number) => join(work, 'profiles', String(ordinal).padStart(2, '0')),
    journal: join(work, 'journal'),
    evidence: join(work, 'evidence'),
    days: join(work, 'evidence', 'days.jsonl'),
    table: join(work, 'evidence', 'table.md'),
    raw: join(work, 'evidence', 'raw'),
  };
}

export type Paths = ReturnType<typeof paths>;

export type Role = 'admin' | 'client' | 'seat';
export type BrowserName = 'msedge' | 'chrome';

export interface PilotPerson {
  /** The seeded user's ordinal (`load-0000NN`); 0 is the administrator. */
  readonly ordinal: number;
  readonly role: Role;
  /** Display name set at `init` (made up, like every seeded user). */
  readonly name: string;
  /** Clients and seats only. */
  readonly browser?: BrowserName;
  /** Learned from the node at every start (`/api/v1/auth/session`). */
  readonly userId?: string;
  readonly sessionId?: string;
}

export interface PilotState {
  readonly createdAt: string;
  /** The node listens on 127.0.0.1 at this port, always the same: the browsers' local stores are per origin. */
  readonly port: number;
  readonly instance: string;
  readonly database: string;
  readonly people: readonly PilotPerson[];
  readonly currentBuild: string;
  readonly builds: readonly { id: string; at: string }[];
  /**
   * Set by `start --tour` (a proof's pilot, never the week's): each scripted client goes through
   * every action kind once, in order, before it chooses at random.
   */
  readonly tour?: boolean;
}

export interface SupervisorState {
  readonly pid: number;
  readonly startedAt: string;
  readonly build: string;
  readonly controlPort: number;
  readonly seatPort: number;
  readonly confine?: string | undefined;
  readonly pauseFile?: string | undefined;
  /** Written every half minute while the supervisor runs. */
  readonly aliveAt: string;
  /** starting, up, paused (a reservation), stopping, down, stopped. */
  readonly phase: string;
  readonly nodePid?: number | undefined;
  /** Set when the supervisor ended by a stop (not a crash). */
  readonly stoppedAt?: string | undefined;
  readonly problem?: string | undefined;
  /** The supervisor's token was elevated (read by the supervisor itself at start). */
  readonly elevated?: boolean | undefined;
  /** The processor mask the supervisor got (hex), inherited by all it starts. */
  readonly affinity?: string | undefined;
}

// eslint-disable-next-line @typescript-eslint/no-unnecessary-type-parameters -- the caller names the file's shape
export function readJson<T>(file: string): T | null {
  try {
    return JSON.parse(readFileSync(file, 'utf8')) as T;
  } catch {
    return null;
  }
}

/** Write and rename: a reader never sees half a file. */
export function writeJson(file: string, value: unknown): void {
  const temporary = `${file}.tmp`;
  writeFileSync(temporary, `${JSON.stringify(value, null, 2)}\n`);
  for (let attempt = 1; ; attempt += 1) {
    try {
      renameSync(temporary, file);
      return;
    } catch (error) {
      const code = (error as NodeJS.ErrnoException).code;
      if (attempt >= 40 || (code !== 'EPERM' && code !== 'EBUSY' && code !== 'EACCES')) throw error;
      Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 50);
    }
  }
}

export function readPilot(p: Paths): PilotState {
  const state = readJson<PilotState>(p.pilotFile);
  if (state === null) throw new Error(`${p.work} holds no pilot (state/pilot.json is missing).`);
  return state;
}

export function readSecret(p: Paths): string {
  if (!existsSync(p.secret)) throw new Error('The pilot secret is missing (secret/run-secret).');
  return readFileSync(p.secret, 'utf8').trim();
}

export function utcDay(at: Date): string {
  return at.toISOString().slice(0, 10);
}
