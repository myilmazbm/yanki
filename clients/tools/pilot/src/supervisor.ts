// The supervisor: the one long-lived process of a running pilot, started through WMI so that it
// belongs to no shell and no application. It brings the pilot up (the LocalDB instance, the node
// from the current build, the clients and the seats), keeps it up (a node that ends is started
// again and the journal says so; a seat whose browser ended is opened again), pauses it while the
// machine is reserved (when a pause file was named), writes each finished UTC day's row, and
// brings everything down on a stop. Its control endpoint and the seats' command surface listen on
// 127.0.0.1 only.
import { randomBytes } from 'node:crypto';
import { appendFileSync, existsSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import type { IncomingMessage, Server, ServerResponse } from 'node:http';
import type { AddressInfo } from 'node:net';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { killNode, readState } from '../../../apps/web/e2e/rig/run-state.ts';
import { sessionToken } from '../../../apps/web/e2e/rig/rig-info.ts';
import { startNode } from '../../../apps/web/e2e/rig/server.ts';
import { ScriptedClient } from './client.ts';
import { judgeDay, tableOf } from './evidence.ts';
import type { DayRow } from './evidence.ts';
import { Journal } from './journal.ts';
import type { JournalEvent } from './journal.ts';
import { paths, readJson, readPilot, readSecret, utcDay, writeJson } from './layout.ts';
import type { Paths, PilotPerson, PilotState, SupervisorState } from './layout.ts';
import {
  affinityOf,
  bindInstance,
  confineProcess,
  imageOf,
  isElevated,
  killTree,
  processesUnder,
  startInstance,
  stopInstance,
} from './machine.ts';
import { readDayReport } from './report.ts';
import { Seat } from './seat.ts';

/** A day's row is read this long after the UTC day ended (its open tabs' last audits are in). */
const DAY_SETTLE_MS = 90 * 60_000;
/**
 * A first reading that fails is read once more this long after the day ended before it stands: an
 * open tab's audit starts by 01:05 UTC and a report that did not reach the server is retried for
 * up to 30 min at a time, so a late completion can come after the first reading.
 */
const DAY_REREAD_MS = 6 * 3600_000;
/** A seat an agent left offline longer than this gets its network back (its next audit). */
const SEAT_OFFLINE_MS = 15 * 60_000;
const TICK_MS = 30_000;

export interface SuperviseOptions {
  readonly work: string;
  readonly confine?: string;
  readonly pauseFile?: string;
  /** Run even when the token is elevated (refused otherwise). */
  readonly allowElevated?: boolean;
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

/** Reads and judges one day (`final` keeps the raw answers); recording is the caller's. */
export async function evidenceFor(
  p: Paths,
  pilot: PilotState,
  journal: Journal,
  secret: string,
  day: string,
  final: boolean,
): Promise<DayRow> {
  const baseUrl = `http://127.0.0.1:${String(pilot.port)}`;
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
      ...(firstDay === undefined ? {} : { firstDay }),
    },
    buildAtStartOf(journal, day),
  );
  return row;
}

export function recordDay(p: Paths, journal: Journal, row: DayRow): void {
  appendFileSync(p.days, `${JSON.stringify(row)}\n`);
  writeFileSync(p.table, tableOf(readDays(p)));
  journal.write('evidence', { day: row.day, verdict: row.verdict, reasons: row.reasons.length });
}

class Supervisor {
  readonly #p: Paths;
  readonly #options: SuperviseOptions;
  readonly #journal: Journal;
  readonly #secret: string;
  #pilot: PilotState;
  #state: SupervisorState;
  readonly #token = randomBytes(24).toString('base64url');
  #clients: ScriptedClient[] = [];
  #seats = new Map<number, Seat>();
  #nodePid: number | undefined;
  #nodeExpectedExit = false;
  #nodeExits: number[] = [];
  #stopping = false;
  #up = false;
  #control: Server | null = null;
  #seatServer: Server | null = null;

  constructor(options: SuperviseOptions) {
    this.#options = options;
    this.#p = paths(options.work);
    this.#journal = new Journal(this.#p.journal);
    this.#secret = readSecret(this.#p);
    this.#pilot = readPilot(this.#p);
    this.#state = {
      pid: process.pid,
      startedAt: new Date().toISOString(),
      build: this.#pilot.currentBuild,
      controlPort: 0,
      seatPort: 0,
      ...(options.confine === undefined ? {} : { confine: options.confine }),
      ...(options.pauseFile === undefined ? {} : { pauseFile: options.pauseFile }),
      aliveAt: new Date().toISOString(),
      phase: 'starting',
    };
  }

  log(line: string): void {
    try {
      appendFileSync(this.#p.supervisorLog, `${new Date().toISOString()} ${line}\n`);
    } catch {
      // Nothing to do about a log that cannot be written.
    }
  }

  #save(patch: Partial<SupervisorState>): void {
    this.#state = { ...this.#state, ...patch, aliveAt: new Date().toISOString() };
    writeJson(this.#p.supervisorFile, this.#state);
  }

  get #baseUrl(): string {
    return `http://127.0.0.1:${String(this.#pilot.port)}`;
  }

  async main(): Promise<void> {
    writeFileSync(this.#p.controlToken, this.#token);
    if (this.#options.confine !== undefined) {
      await confineProcess(process.pid, this.#options.confine);
      this.log(`confined to processors ${this.#options.confine}`);
    }
    // What this process really got: its token and its processor mask (inherited by all it starts).
    const elevated = await isElevated();
    const affinity = await affinityOf(process.pid);
    this.#save({ elevated, affinity });
    this.#control = await this.#listen((request, response) => this.#onControl(request, response));
    this.#seatServer = await this.#listen((request, response) => this.#onSeat(request, response));
    this.#save({
      controlPort: (this.#control.address() as AddressInfo).port,
      seatPort: (this.#seatServer.address() as AddressInfo).port,
    });
    this.#journal.write('supervisor-start', {
      build: this.#pilot.currentBuild,
      pid: process.pid,
      confine: this.#options.confine ?? null,
      affinity,
      elevated,
      pauseFile: this.#options.pauseFile !== undefined,
    });
    this.log(
      `started, build ${this.#pilot.currentBuild}, token ${elevated ? 'ELEVATED' : 'not elevated'}, processors ${affinity}`,
    );
    if (elevated && this.#options.allowElevated !== true) {
      this.#journal.write('problem', {
        message:
          'the supervisor runs elevated; refused (start it from an ordinary terminal, or pass --allow-elevated)',
      });
      this.#save({ problem: 'the supervisor runs with an elevated token; refused' });
      await this.stop('refused: elevated token');
      return;
    }

    while (!this.#stopping) {
      try {
        if (this.#reserved()) {
          await this.#pause();
          continue;
        }
        if (!this.#up) await this.#bringUp();
        await this.#tick();
      } catch (error) {
        const text = error instanceof Error ? (error.stack ?? error.message) : String(error);
        this.log(`problem: ${text}`);
        this.#journal.write('problem', { message: String(error).slice(0, 400) });
        this.#save({ problem: String(error).slice(0, 400) });
        if (this.#up) await this.#bringDown('a problem in the supervisor').catch(() => undefined);
        await this.#sleep(60_000);
      }
      await this.#sleep(TICK_MS);
    }
  }

  async #sleep(ms: number): Promise<void> {
    const until = Date.now() + ms;
    while (!this.#stopping && Date.now() < until) await sleep(Math.min(1_000, until - Date.now()));
  }

  #reserved(): boolean {
    return this.#options.pauseFile !== undefined && existsSync(this.#options.pauseFile);
  }

  async #pause(): Promise<void> {
    let reason = 'the machine is reserved';
    try {
      const text = readFileSync(this.#options.pauseFile ?? '', 'utf8')
        .split('\n')[0]
        ?.trim();
      if (text !== undefined && text !== '')
        reason = `the machine is reserved (${text.slice(0, 160)})`;
    } catch {
      // The flag went away meanwhile.
    }
    this.#journal.write('pause', { reason });
    this.log(`pause: ${reason}`);
    if (this.#up) await this.#bringDown('reserved');
    this.#save({ phase: 'paused' });
    while (!this.#stopping && this.#reserved()) await this.#sleep(15_000);
    if (!this.#stopping) {
      this.#journal.write('unpause');
      this.log('unpause');
    }
  }

  async #bringUp(): Promise<void> {
    this.#save({ phase: 'starting' });
    const { instance } = this.#pilot;
    // What a crashed run may have left: its node, its browsers.
    const previous = readState(this.#p.node)?.nodePid;
    await killNode(previous);
    for (const pid of await processesUnder(this.#p.profiles, ['msedge.exe', 'chrome.exe']))
      await killTree(pid);
    await startInstance(instance);
    this.log(await bindInstance(instance, this.#options.confine));

    await this.#startNode(false);

    await this.#learnSessions();
    const watched = this.#pilot.people.filter((person) => person.role !== 'admin');
    const environment = (person: PilotPerson) => ({
      baseUrl: this.#baseUrl,
      secret: this.#secret,
      profileDir: this.#p.profile(person.ordinal),
      journal: this.#journal,
      memoryFile: join(this.#p.state, `person-${String(person.ordinal).padStart(2, '0')}.json`),
    });
    this.#clients = watched
      .filter((person) => person.role === 'client')
      .map(
        (person) =>
          new ScriptedClient(
            person,
            environment(person),
            watched.filter((other) => other.ordinal !== person.ordinal).map((other) => other.name),
            this.#pilot.tour === true,
          ),
      );
    this.#clients.forEach((client, index) => {
      client.start(index * 4_000);
    });
    this.#seats = new Map(
      watched
        .filter((person) => person.role === 'seat')
        .map((person) => [person.ordinal, new Seat(person, environment(person))]),
    );
    for (const seat of this.#seats.values()) {
      await seat.launch().catch((error: unknown) => {
        this.#journal.write('action', {
          ordinal: seat.ordinal,
          role: 'seat',
          action: 'launch',
          ok: false,
          error: String(error).slice(0, 300),
        });
      });
    }
    this.#up = true;
    this.#save({ phase: 'up', problem: undefined });
    this.log(`up: ${String(this.#clients.length)} clients, ${String(this.#seats.size)} seats`);
  }

  async #startNode(again: boolean): Promise<void> {
    const build = this.#p.build(this.#pilot.currentBuild);
    this.#nodeExpectedExit = false;
    const child = await startNode({
      runDir: this.#p.node,
      instance: this.#pilot.instance,
      database: this.#pilot.database,
      port: this.#pilot.port,
      webDir: join(build, 'server', 'web'),
      program: join(build, 'server', 'yanki.exe'),
    });
    this.#nodePid = child.pid;
    this.#journal.write('node-start', { build: this.#pilot.currentBuild, pid: child.pid, again });
    this.log(`node ${String(child.pid)} ready on ${this.#baseUrl}`);
    child.on('exit', (code) => {
      if (this.#nodePid !== child.pid) return;
      this.#nodePid = undefined;
      const expected = this.#nodeExpectedExit;
      this.#journal.write('node-exit', { code, expected, pid: child.pid });
      this.log(
        `node ${String(child.pid)} exited with ${String(code)}${expected ? '' : ' (unexpected)'}`,
      );
      if (!expected) this.#nodeExits.push(Date.now());
    });
    this.#save({ nodePid: child.pid });
  }

  /** Each person's user and session id, from the node (the sessions are the seeded ones). */
  async #learnSessions(): Promise<void> {
    const people: PilotPerson[] = [];
    for (const person of this.#pilot.people) {
      const response = await fetch(`${this.#baseUrl}/api/v1/auth/session`, {
        headers: { Authorization: `Bearer ${sessionToken(person.ordinal, this.#secret)}` },
        signal: AbortSignal.timeout(30_000),
      });
      if (response.status !== 200)
        throw new Error(
          `the session of ${person.role} ${String(person.ordinal)} answered ${String(response.status)}`,
        );
      const session = (await response.json()) as { userId: string; sessionId: string };
      people.push({ ...person, userId: session.userId, sessionId: session.sessionId });
    }
    this.#pilot = { ...readPilot(this.#p), people };
    writeJson(this.#p.pilotFile, this.#pilot);
  }

  async #bringDown(reason: string): Promise<void> {
    this.#save({ phase: 'stopping' });
    this.log(`bringing down: ${reason}`);
    await Promise.all(this.#clients.map((client) => client.stop()));
    await Promise.all([...this.#seats.values()].map((seat) => seat.close()));
    this.#clients = [];
    this.#seats.clear();
    this.#nodeExpectedExit = true;
    await killNode(this.#nodePid);
    this.#nodePid = undefined;
    for (const pid of await processesUnder(this.#p.profiles, ['msedge.exe', 'chrome.exe']))
      await killTree(pid);
    await stopInstance(this.#pilot.instance);
    this.#up = false;
    this.#save({ phase: 'down', nodePid: undefined });
  }

  async #tick(): Promise<void> {
    this.#save({});
    // A node that ended on its own is started again (what the service's recovery would do).
    if (this.#up && this.#nodePid === undefined && !this.#nodeExpectedExit) {
      const recent = this.#nodeExits.filter((at) => Date.now() - at < 10 * 60_000);
      this.#nodeExits = recent;
      if (recent.length >= 5) throw new Error('the node ended five times in ten minutes');
      await this.#startNode(true);
    }
    // A seat an agent left offline too long gets its network back: its next audit needs it.
    for (const seat of this.#seats.values()) {
      const since = seat.cutSince;
      if (since !== null && Date.now() - since > SEAT_OFFLINE_MS) {
        await seat.restore().catch(() => undefined);
        this.#journal.write('seat-restored', {
          ordinal: seat.ordinal,
          minutes: Math.round((Date.now() - since) / 60_000),
        });
      }
    }
    // A seat whose browser ended is opened again.
    for (const seat of this.#seats.values()) {
      if (!seat.browserRunning) {
        await seat.close();
        await seat
          .launch()
          .then(() => {
            this.#journal.write('recovery', {
              ordinal: seat.ordinal,
              role: 'seat',
              how: 'browser opened again',
            });
          })
          .catch(() => undefined);
      }
    }
    await this.#evidence();
  }

  /**
   * Every finished UTC day since the pilot's first (a day it did not run included) gets its row
   * once, 90 min after it ends. A report that cannot be read is tried again on the next ticks; a
   * day whose report still cannot be read a day later is recorded as failed, saying why.
   */
  async #evidence(): Promise<void> {
    if (this.#nodePid === undefined) return;
    const first = this.#journal.days()[0];
    if (first === undefined) return;
    const recorded = new Set(readDays(this.#p).map((row) => row.day));
    for (const day of daysBetween(first, utcDay(new Date()))) {
      if (recorded.has(day)) continue;
      const end = Date.parse(`${day}T00:00:00Z`) + 24 * 3600_000;
      if (Date.now() < end + DAY_SETTLE_MS) continue;
      const pending = join(this.#p.evidence, `first-reading-${day}.json`);
      const first = readJson<DayRow>(pending);
      if (first !== null && Date.now() < end + DAY_REREAD_MS) continue;
      const read = await evidenceFor(this.#p, this.#pilot, this.#journal, this.#secret, day, true);
      const unread = read.reasons.some((reason) =>
        reason.startsWith('the loss-audit report could not be read'),
      );
      if (unread && Date.now() < end + DAY_SETTLE_MS + 24 * 3600_000) continue;
      // A failed first reading is kept and read once more later; the second reading stands.
      if (read.verdict === 'failed' && first === null && Date.now() < end + DAY_REREAD_MS) {
        writeJson(pending, read);
        this.log(`day ${day}: first reading failed (${read.reasons.join('; ')}); read again later`);
        continue;
      }
      const row: DayRow =
        first === null
          ? read
          : { ...read, reread: { firstReadAt: first.readAt, firstReasons: first.reasons } };
      recordDay(this.#p, this.#journal, row);
      rmSync(pending, { force: true });
      this.log(
        `day ${day}: ${row.verdict}${row.reasons.length > 0 ? ` (${row.reasons.join('; ')})` : ''}`,
      );
    }
  }

  async stop(reason: string): Promise<void> {
    if (this.#stopping) return;
    this.#stopping = true;
    try {
      if (this.#up || this.#nodePid !== undefined) await this.#bringDown(reason);
      else await stopInstance(this.#pilot.instance);
    } finally {
      this.#journal.write('supervisor-stop', { reason });
      this.#save({ phase: 'stopped', stoppedAt: new Date().toISOString(), nodePid: undefined });
      this.log(`stopped: ${reason}`);
      this.#control?.close();
      this.#seatServer?.close();
      setTimeout(() => process.exit(0), 500).unref();
    }
  }

  status(): Record<string, unknown> {
    return {
      phase: this.#state.phase,
      build: this.#pilot.currentBuild,
      startedAt: this.#state.startedAt,
      nodePid: this.#nodePid ?? null,
      node: this.#baseUrl,
      confine: this.#options.confine ?? null,
      affinity: this.#state.affinity ?? null,
      elevated: this.#state.elevated ?? null,
      pauseFile: this.#options.pauseFile ?? null,
      clients: this.#clients.map((client) => client.status()),
      seats: [...this.#seats.values()].map((seat) => ({
        ordinal: seat.ordinal,
        name: seat.name,
        browser: seat.browser,
        running: seat.browserRunning,
      })),
    };
  }

  #listen(handler: (request: IncomingMessage, response: ServerResponse) => Promise<void>) {
    return new Promise<Server>((resolve, reject) => {
      const server = createServer((request, response) => {
        handler(request, response).catch((error: unknown) => {
          response.writeHead(500, { 'content-type': 'text/plain; charset=utf-8' });
          response.end(`ERROR: ${String(error)}`);
        });
      });
      server.on('error', reject);
      server.listen(0, '127.0.0.1', () => {
        resolve(server);
      });
    });
  }

  async #onControl(request: IncomingMessage, response: ServerResponse): Promise<void> {
    if (request.headers['x-pilot-token'] !== this.#token) {
      response.writeHead(403).end();
      return;
    }
    if (request.method === 'GET' && request.url === '/status') {
      response.writeHead(200, { 'content-type': 'application/json' });
      response.end(JSON.stringify(this.status()));
      return;
    }
    if (request.method === 'POST' && request.url === '/stop') {
      response.writeHead(202).end();
      await this.stop('stop command');
      return;
    }
    response.writeHead(404).end();
  }

  async #onSeat(request: IncomingMessage, response: ServerResponse): Promise<void> {
    const match = /^\/seat\/(\d+)$/.exec(request.url ?? '');
    if (request.method !== 'POST' || match?.[1] === undefined) {
      response.writeHead(404).end();
      return;
    }
    // Only a shell's request: JSON, and no Origin (a web page's cross-site request carries one).
    if (request.headers.origin !== undefined) {
      response.writeHead(403, { 'content-type': 'text/plain; charset=utf-8' });
      response.end('requests from a web page are refused');
      return;
    }
    if (!/^application\/json\s*(;|$)/i.test(request.headers['content-type'] ?? '')) {
      response.writeHead(415, { 'content-type': 'text/plain; charset=utf-8' });
      response.end('the body must be application/json');
      return;
    }
    const chunks: Buffer[] = [];
    for await (const chunk of request) chunks.push(chunk as Buffer);
    const body = JSON.parse(Buffer.concat(chunks).toString('utf8') || '{}') as {
      command?: string;
      args?: string[];
    };
    const seat = this.#seats.get(Number(match[1]));
    const send = (status: number, text: string) => {
      response.writeHead(status, { 'content-type': 'text/plain; charset=utf-8' });
      response.end(text);
    };
    if (seat === undefined) {
      send(
        404,
        `no seat ${match[1]}; seats: ${[...this.#seats.keys()].join(', ') || 'none (is the pilot up?)'}`,
      );
      return;
    }
    send(200, await seat.run(body.command ?? 'look', (body.args ?? []).map(String)));
  }
}

export async function supervise(options: SuperviseOptions): Promise<void> {
  const supervisor = new Supervisor(options);
  process.on('unhandledRejection', (reason) => {
    supervisor.log(`unhandled rejection: ${String(reason)}`);
  });
  process.on('uncaughtException', (error) => {
    supervisor.log(`uncaught exception: ${error.stack ?? error.message}`);
  });
  process.on('SIGINT', () => {
    void supervisor.stop('interrupted');
  });
  await supervisor.main();
}

/** The supervisor of the work folder, if one is running (its pid is alive and still node.exe). */
export async function runningSupervisor(p: Paths): Promise<SupervisorState | null> {
  const state = readJson<SupervisorState>(p.supervisorFile);
  if (state === null || state.stoppedAt !== undefined) return null;
  const image = await imageOf(state.pid);
  return image !== null && image.toLowerCase() === 'node.exe' ? state : null;
}
