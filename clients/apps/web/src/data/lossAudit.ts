/**
 * When the web app runs the loss audit (docs/m3-plan.md T12, §1.3 line 8, P17 (c), P20 (az)).
 *
 * The pilot's proof that nothing was lost is one row per (UTC day, session) on the server, and a
 * row counts only when the session completed an audit that day. The audit itself is the core's
 * (`ChatClient.runLossAudit`: it checks the conversations changed since its last completed run
 * and reports `audit_completed` at its end, also when nothing changed); this module only decides
 * when it runs, in the tab that runs the engine:
 *
 * - **First run of a page load:** after the session has the server's list (`listSynced`, the first
 *   `/sync` of this client, which comes after the first screen is drawn), 1–3 s later: short, so
 *   a session-day of a few seconds (a quick look from a link) still completes one, and spread a
 *   little so the page loads of a morning do not ask at the same second. A session that
 *   starts close to UTC midnight runs before midnight (the row of that day is born by that
 *   `/sync` and closes only with a completion the same day).
 * - **Once per UTC day:** a completed run is remembered for this session and UTC day in the
 *   user's local store (`yanki.web.lossAudit`, deleted with the local data), so a reload or
 *   another tab of the same session-day does not run again. A tab that stays open runs again in
 *   the first hour after the next UTC midnight (5–65 min after it, spread so a building of open
 *   tabs does not ask at once, and late enough for a client clock a few minutes off). The wait
 *   follows the wall clock in steps of at most five minutes, so a computer that slept still runs
 *   the day's audit when it wakes.
 * - **Again the same day when the failed sends change:** the server's row keeps the failed-send
 *   count of the session's latest completion that day, and §1.3 line 8 counts the ones the user did
 *   not resolve. So when the number of failed sends differs from the one at this session-day's
 *   last completed run (a send failed later, or one was retried or discarded), the audit runs
 *   again 30 s later. Only conversations changed since then are digested, so such a run is mostly
 *   its completion report.
 * - **Quiet** on a node that does not run the audit (the latest `Welcome` of this page did not
 *   announce `limits.lossAuditEnabled`; the node's option is off by default, P17 (c)): no run, no
 *   retry, no mark; a later `Welcome` of the same page that announces it starts the schedule like a
 *   connection that came back. The announcement is not remembered across page loads (the core's
 *   `ChatState.limits`), so a reload waits for its own `Welcome`.
 * - **Quiet** while the connection is not open or the browser is offline (it waits for the
 *   connection, then 1–3 s), below feature level 3, and whenever the engine does not run here
 *   (another tab is the active one, the tab is out of date, no session): the data layer starts
 *   this with the engine and stops it with the engine (`DataLayer`'s wiring).
 * - **A failed run** (the completion report did not reach the server: offline, a 429 of the
 *   intake's bucket, a 503; or a conversation is still undecided, so none was sent) is tried again
 *   after 1, 2, 4 … up to 60 min (±25 %), and before the UTC day ends while that day has no
 *   completed run. The pause starts again from one minute after a completed run or a new page.
 *   Never two runs at once.
 * - **After a refused digest request** (`429`, the server's budget) no run starts before the pause
 *   the server named, or an hour when it named none, whatever else would start one on this page.
 *
 * The core obeys the announcement too (`runLossAudit` on a node that did not announce it sends
 * nothing and says `disabled`; a new `Welcome` without it during a run ends the run between two
 * conversations the same way), so such a run waits like the quiet states above instead of
 * counting as a failure.
 *
 * Stopping aborts a run between its conversations, and an aborted run sends no completion report;
 * the engine chunk's wrapper also closes the client's HTTP then (`engine.ts`), so nothing of a
 * stopped run reaches the server under a later session.
 */
import { FEATURE_LEVEL_M3 } from '@yanki/core';
import type {
  ChatClient,
  KvStore,
  Logger,
  LossAuditResult,
  NetworkMonitor,
  TimerHost,
} from '@yanki/core';

/**
 * `kv` key of the last completed run: `{ sessionId, day, failed }`, `failed` the number of failed
 * sends seen when it completed (deleted with the local data).
 */
export const LOSS_AUDIT_MARK_KEY = 'yanki.web.lossAudit';

const SECOND = 1_000;
const MINUTE = 60 * SECOND;
const DAY = 24 * 60 * MINUTE;

/** The schedule's times (milliseconds). */
export const LOSS_AUDIT_TIMES = {
  /**
   * First run of a page load (or after the connection came back): this plus up to `firstSpread`.
   * Short, so a session-day that lasts a few seconds still completes its audit (§1.3 line 8 fails
   * the day otherwise); `listSynced` comes after the first screen is drawn, and a run is a few
   * sequential requests.
   */
  first: 1 * SECOND,
  firstSpread: 2 * SECOND,
  /** A completed run today, then the number of failed sends changed: run again this much later. */
  recheck: 30 * SECOND,
  /** The next day's run: this long after UTC midnight plus up to `daySpread`. */
  dayStart: 5 * MINUTE,
  daySpread: 60 * MINUTE,
  /** Retry after a failed run: doubles from `retryFirst` up to `retryMax`, ±25 %. */
  retryFirst: MINUTE,
  retryMax: 60 * MINUTE,
  /** A run meant for the current UTC day starts at least this long before its end. */
  beforeMidnight: 30 * SECOND,
  /** The longest single timer: the wait follows the wall clock (a computer that slept). */
  step: 5 * MINUTE,
} as const;

export interface LossAuditScheduleOptions {
  readonly client: Pick<ChatClient, 'store' | 'runLossAudit'>;
  /** The user's local store (the mark of the last completed run). */
  readonly kv: KvStore;
  readonly sessionId: string;
  readonly timers: TimerHost;
  readonly network: NetworkMonitor;
  readonly logger: Logger;
  /** `[0, 1)`; `Math.random` by default. */
  readonly random?: () => number;
}

/** The UTC day of `ms`, `YYYY-MM-DD`. */
function utcDay(ms: number): string {
  return new Date(ms).toISOString().slice(0, 10);
}

function nextMidnight(ms: number): number {
  return (Math.floor(ms / DAY) + 1) * DAY;
}

function parseMark(
  text: string | undefined,
): { sessionId: string; day: string; failed?: number } | undefined {
  if (text === undefined) return undefined;
  try {
    const parsed = JSON.parse(text) as {
      sessionId?: unknown;
      day?: unknown;
      failed?: unknown;
    } | null;
    if (typeof parsed?.sessionId !== 'string' || typeof parsed.day !== 'string') return undefined;
    const mark: { sessionId: string; day: string; failed?: number } = {
      sessionId: parsed.sessionId,
      day: parsed.day,
    };
    if (typeof parsed.failed === 'number') mark.failed = parsed.failed;
    return mark;
  } catch {
    return undefined;
  }
}

/** An error for a log line: its type and message, never data. */
function describe(error: unknown): string {
  return error instanceof Error ? `${error.name}: ${error.message}` : typeof error;
}

/** Starts the schedule for one running client; returns the stop function. */
export function scheduleLossAudit(options: LossAuditScheduleOptions): () => void {
  const { client, kv, sessionId, timers, network, logger } = options;
  const random = options.random ?? Math.random;
  const signal = { aborted: false };
  let stopped = false;
  let loaded = false;
  let running = false;
  /** Due but not ready: the next change that makes it ready schedules the run. */
  let waiting = false;
  let failures = 0;
  /** The UTC day of this session's last completed run. */
  let doneDay: string | undefined;
  /** The failed sends seen when that run completed; unknown: no same-day re-run. */
  let doneFailed: number | undefined;
  /** Wall-clock time of the next run; `null` until the list is synced. */
  let dueAt: number | null = null;
  /** No run before this: the server refused a digest request (`429`). */
  let notBefore = 0;
  let timer: unknown = null;

  const ready = (): boolean => {
    const state = client.store.getState();
    return (
      state.listSynced &&
      state.connection === 'open' &&
      state.featureLevel >= FEATURE_LEVEL_M3 &&
      state.limits.lossAuditEnabled &&
      network.online
    );
  };

  /**
   * The failed sends now, from the store's view of the queue. The schedule compares this with
   * itself (the count at the last completion), never with the core's reported number, so a send
   * the views do not show cannot make it run again and again.
   */
  const failedNow = (): number => {
    let count = 0;
    for (const conversation of client.store.getState().conversations) {
      for (const entry of conversation.outbox) if (entry.state === 'failed') count += 1;
    }
    return count;
  };

  /** Today's run is done, but the failed sends changed since: it runs again (§1.3 line 8). */
  const owesRecheck = (now: number): boolean =>
    doneFailed !== undefined && doneDay === utcDay(now) && failedNow() !== doneFailed;

  /** A short wait, ending before UTC midnight when the day's run is still owed. */
  const soon = (now: number): number => {
    const wait = LOSS_AUDIT_TIMES.first + random() * LOSS_AUDIT_TIMES.firstSpread;
    if (doneDay === utcDay(now)) return now + wait;
    const left = nextMidnight(now) - now - LOSS_AUDIT_TIMES.beforeMidnight;
    return now + Math.max(0, Math.min(wait, left));
  };

  const nextDay = (now: number): number =>
    nextMidnight(now) + LOSS_AUDIT_TIMES.dayStart + random() * LOSS_AUDIT_TIMES.daySpread;

  const retry = (now: number): number => {
    const base = Math.min(
      LOSS_AUDIT_TIMES.retryFirst * 2 ** Math.min(failures - 1, 16),
      LOSS_AUDIT_TIMES.retryMax,
    );
    let wait = base * (0.75 + random() * 0.5);
    const left = nextMidnight(now) - now - LOSS_AUDIT_TIMES.beforeMidnight;
    // The day's run is still owed: one more try before the day ends (not a loop at its edge).
    if (doneDay !== utcDay(now) && left >= 15 * SECOND) wait = Math.min(wait, left);
    return now + wait;
  };

  const arm = (): void => {
    if (timer !== null) timers.clearTimeout(timer);
    timer = null;
    if (stopped || dueAt === null) return;
    const wait = Math.max(
      0,
      Math.min(Math.max(dueAt, notBefore) - timers.now(), LOSS_AUDIT_TIMES.step),
    );
    timer = timers.setTimeout(() => {
      timer = null;
      tick();
    }, wait);
  };

  const run = async (): Promise<void> => {
    running = true;
    let result: LossAuditResult | undefined;
    try {
      result = await client.runLossAudit({ signal });
    } catch (error) {
      logger.warn('loss audit run failed', { error: describe(error) });
    }
    running = false;
    if (stopped) return;
    if (result?.retryAfterMs !== undefined) notBefore = timers.now() + result.retryAfterMs;
    if (result?.disabled === true) {
      // The node stopped announcing the audit between the check and the run: not a failure; the
      // next change of the store that makes it ready schedules the run again.
      waiting = true;
      return;
    }
    const now = timers.now();
    if (result?.reported === true) {
      failures = 0;
      doneDay = utcDay(now);
      doneFailed = failedNow();
      logger.info('loss audit completed', {
        conversationsChecked: result.conversationsChecked,
        mismatches: result.mismatches,
        failedOperations: result.failedOperations,
        requests: result.requests,
        budgetExhausted: result.budgetExhausted,
      });
      dueAt = nextDay(now);
      arm();
      await kv
        .set(LOSS_AUDIT_MARK_KEY, JSON.stringify({ sessionId, day: doneDay, failed: doneFailed }))
        .catch(() => undefined);
      return;
    }
    failures += 1;
    if (result !== undefined) logger.warn('loss audit run not completed; retrying');
    dueAt = retry(now);
    arm();
  };

  function tick(): void {
    if (stopped || running || dueAt === null) return;
    const now = timers.now();
    if (now < Math.max(dueAt, notBefore)) {
      arm();
      return;
    }
    if (doneDay === utcDay(now) && !owesRecheck(now)) {
      dueAt = nextDay(now);
      arm();
      return;
    }
    if (!ready()) {
      waiting = true;
      return;
    }
    waiting = false;
    void run();
  }

  const onChange = (): void => {
    if (stopped || running || !loaded) return;
    if (dueAt === null) {
      if (!client.store.getState().listSynced) return;
      dueAt = soon(timers.now());
      arm();
      return;
    }
    if (waiting && ready()) {
      waiting = false;
      dueAt = soon(timers.now());
      arm();
      return;
    }
    // Not after a failed run: its growing pause holds (a 429 or 503 is not asked again sooner).
    const now = timers.now();
    if (!waiting && failures === 0 && dueAt > now + LOSS_AUDIT_TIMES.recheck && owesRecheck(now)) {
      dueAt = now + LOSS_AUDIT_TIMES.recheck;
      arm();
    }
  };

  const offStore = client.store.subscribe(onChange);
  const offNetwork = network.subscribe(onChange);
  void (async () => {
    const mark = parseMark(await kv.get(LOSS_AUDIT_MARK_KEY).catch(() => undefined));
    if (mark?.sessionId === sessionId) {
      doneDay = mark.day;
      doneFailed = mark.failed;
    }
    loaded = true;
    onChange();
  })();

  return () => {
    stopped = true;
    signal.aborted = true;
    if (timer !== null) timers.clearTimeout(timer);
    timer = null;
    offStore();
    offNetwork();
  };
}
