// The loss audit's schedule (src/data/lossAudit.ts): after the list is synced, once per UTC day
// and session (again when the failed sends change), before midnight for a session that starts
// just before it, quiet until the
// connection is open, and a failed run tried again with a growing pause, never two at once;
// silent on a node that does not announce the audit.
import { MemoryStorage, noopLogger } from '@yanki/core';
import type { ChatClient, LossAuditResult, NetworkMonitor, TimerHost } from '@yanki/core';
import { expect, test, vi } from 'vitest';
import { createClient, scheduleClientLossAudit } from '../../src/data/engine.ts';
import { LOSS_AUDIT_MARK_KEY, scheduleLossAudit } from '../../src/data/lossAudit.ts';
import type { AppServices } from '../../src/platform/services.tsx';

// The virtual clock takes real turns of the event loop, up to four seconds of them in one test: its
// total is no claim, and five seconds is too near on a busy machine.
vi.setConfig({ testTimeout: 30_000 });

const SECOND = 1_000;
const MINUTE = 60 * SECOND;
const HOUR = 60 * MINUTE;
const DAY_1 = Date.parse('2026-12-01T00:00:00Z');
const DAY_2 = Date.parse('2026-12-02T00:00:00Z');
const DAY_3 = Date.parse('2026-12-03T00:00:00Z');

const settle = () =>
  new Promise<void>((resolve) => {
    setTimeout(resolve, 0);
  });

/** A virtual wall clock with its timers. */
class Clock implements TimerHost {
  private readonly timers = new Map<number, { at: number; run: () => void }>();
  private id = 0;
  constructor(public time: number) {}
  setTimeout(run: () => void, ms: number): unknown {
    this.id += 1;
    this.timers.set(this.id, { at: this.time + ms, run });
    return this.id;
  }
  clearTimeout(handle: unknown): void {
    this.timers.delete(handle as number);
  }
  now(): number {
    return this.time;
  }
  pending(): number {
    return this.timers.size;
  }
  async advance(ms: number): Promise<void> {
    const end = this.time + ms;
    for (;;) {
      await settle();
      let due: [number, { at: number; run: () => void }] | undefined;
      for (const entry of this.timers) {
        if (entry[1].at <= end && (due === undefined || entry[1].at < due[1].at)) due = entry;
      }
      if (due === undefined) break;
      this.timers.delete(due[0]);
      this.time = Math.max(this.time, due[1].at);
      due[1].run();
    }
    this.time = end;
    await settle();
  }
}

function result(reported: boolean): LossAuditResult {
  return {
    conversationsChecked: 1,
    mismatches: 0,
    failedOperations: 0,
    requests: 1,
    budgetExhausted: false,
    reported,
    disabled: false,
  };
}

interface StoreState {
  listSynced: boolean;
  connection: string;
  featureLevel: number;
  limits: { lossAuditEnabled: boolean };
  conversations: { outbox: { state: string }[] }[];
}

function rig(start: number, options: { sessionId?: string; storage?: MemoryStorage } = {}) {
  const clock = new Clock(start);
  const storage = options.storage ?? new MemoryStorage();
  let state: StoreState = {
    listSynced: false,
    connection: 'open',
    featureLevel: 3,
    limits: { lossAuditEnabled: true },
    conversations: [{ outbox: [] }],
  };
  const listeners = new Set<() => void>();
  const runs: { at: number; signal: { readonly aborted: boolean } }[] = [];
  let answer: () => Promise<LossAuditResult> = () => Promise.resolve(result(true));
  const client = {
    store: {
      getState: () => state,
      subscribe: (listener: () => void) => {
        listeners.add(listener);
        return () => listeners.delete(listener);
      },
    },
    runLossAudit: (run?: { signal?: { readonly aborted: boolean } }) => {
      runs.push({ at: clock.time, signal: run?.signal ?? { aborted: false } });
      return answer();
    },
  } as unknown as Pick<ChatClient, 'store' | 'runLossAudit'>;
  const network: NetworkMonitor = { online: true, subscribe: () => () => undefined };
  const stop = scheduleLossAudit({
    client,
    kv: storage.kv,
    sessionId: options.sessionId ?? 'session-1',
    timers: clock,
    network,
    logger: noopLogger,
    random: () => 0.5,
  });
  return {
    clock,
    storage,
    runs,
    stop,
    set(partial: Partial<StoreState>) {
      state = { ...state, ...partial };
      for (const listener of listeners) listener();
    },
    answer(next: () => Promise<LossAuditResult>) {
      answer = next;
    },
  };
}

test('runs after the list is synced, then once per UTC day and session', async () => {
  const tab = rig(DAY_1 + 10 * HOUR);
  await tab.clock.advance(MINUTE);
  expect(tab.runs).toHaveLength(0); // the list is not the server's yet

  tab.set({ listSynced: true });
  await tab.clock.advance(SECOND);
  expect(tab.runs).toHaveLength(0); // not on the way to the first screen
  await tab.clock.advance(2 * SECOND);
  expect(tab.runs).toHaveLength(1); // soon enough for a session-day of a few seconds
  expect(JSON.parse((await tab.storage.kv.get(LOSS_AUDIT_MARK_KEY)) ?? '{}')).toEqual({
    sessionId: 'session-1',
    day: '2026-12-01',
    failed: 0,
  });

  // A reload of the same session that day: nothing more.
  tab.stop();
  const reload = rig(tab.clock.time, { storage: tab.storage });
  reload.set({ listSynced: true });
  await reload.clock.advance(HOUR);
  expect(reload.runs).toHaveLength(0);

  // The tab stays open: the next UTC day's run comes in its first hour, by the wall clock.
  await reload.clock.advance(DAY_2 - reload.clock.time + 4 * MINUTE);
  expect(reload.runs).toHaveLength(0);
  await reload.clock.advance(HOUR);
  expect(reload.runs).toHaveLength(1);
  reload.stop();

  // Another session of the same user on this device runs its own.
  const other = rig(reload.clock.time, { storage: tab.storage, sessionId: 'session-2' });
  other.set({ listSynced: true });
  await other.clock.advance(20 * SECOND);
  expect(other.runs).toHaveLength(1);
  other.stop();
});

test('a session that starts just before UTC midnight runs before it', async () => {
  const tab = rig(DAY_2 - 12 * SECOND);
  tab.set({ listSynced: true });
  await tab.clock.advance(SECOND);
  expect(tab.runs.map((run) => new Date(run.at).toISOString().slice(0, 10))).toEqual([
    '2026-12-01',
  ]);
  tab.stop();
});

test('a send that fails or is resolved after the day’s run makes it run again the same day', async () => {
  const tab = rig(DAY_1 + 10 * HOUR);
  tab.set({ listSynced: true });
  await tab.clock.advance(3 * SECOND);
  expect(tab.runs).toHaveLength(1);

  // A send fails an hour later: the row would keep the morning's 0 without another run.
  await tab.clock.advance(HOUR);
  tab.set({ conversations: [{ outbox: [{ state: 'failed' }] }] });
  await tab.clock.advance(29 * SECOND);
  expect(tab.runs).toHaveLength(1);
  await tab.clock.advance(SECOND);
  expect(tab.runs).toHaveLength(2);
  await tab.clock.advance(HOUR);
  expect(tab.runs).toHaveLength(2); // nothing changed since

  // A reload with the same failed send runs nothing more; the user discards it: one more run.
  tab.stop();
  const reload = rig(tab.clock.time, { storage: tab.storage });
  reload.set({ listSynced: true, conversations: [{ outbox: [{ state: 'failed' }] }] });
  await reload.clock.advance(HOUR);
  expect(reload.runs).toHaveLength(0);
  reload.set({ conversations: [{ outbox: [] }] });
  await reload.clock.advance(30 * SECOND);
  expect(reload.runs).toHaveLength(1);

  // A re-run whose report fails keeps its growing pause, whatever changes meanwhile.
  reload.answer(() => Promise.resolve(result(false)));
  reload.set({ conversations: [{ outbox: [{ state: 'failed' }] }] });
  await reload.clock.advance(30 * SECOND);
  expect(reload.runs).toHaveLength(2);
  reload.set({ conversations: [{ outbox: [{ state: 'failed' }, { state: 'failed' }] }] });
  await reload.clock.advance(50 * SECOND);
  expect(reload.runs).toHaveLength(2); // the first pause is a minute
  await reload.clock.advance(10 * SECOND);
  expect(reload.runs).toHaveLength(3);
  reload.stop();
});

test('quiet until the connection is open; a failed run waits longer each time, never twice at once', async () => {
  const tab = rig(DAY_1 + 9 * HOUR);
  tab.set({ listSynced: true, connection: 'connecting' });
  await tab.clock.advance(10 * MINUTE);
  expect(tab.runs).toHaveLength(0);

  tab.answer(() => Promise.resolve(result(false))); // the report did not reach the server
  tab.set({ connection: 'open' });
  await tab.clock.advance(15 * SECOND);
  expect(tab.runs).toHaveLength(1);
  await tab.clock.advance(MINUTE);
  expect(tab.runs).toHaveLength(2);
  await tab.clock.advance(MINUTE);
  expect(tab.runs).toHaveLength(2); // the second pause is two minutes
  await tab.clock.advance(MINUTE);
  expect(tab.runs).toHaveLength(3);

  // A run that does not end holds every later one back; stopping aborts it.
  tab.answer(() => new Promise<LossAuditResult>(() => undefined));
  await tab.clock.advance(4 * MINUTE);
  expect(tab.runs).toHaveLength(4);
  await tab.clock.advance(3 * HOUR);
  expect(tab.runs).toHaveLength(4);
  tab.stop();
  expect(tab.runs[3]?.signal.aborted).toBe(true);
  expect(await tab.storage.kv.get(LOSS_AUDIT_MARK_KEY)).toBeUndefined();
});

test('a failed run’s pause grows to an hour, starts over after a completed run, and waits out a 429', async () => {
  const tab = rig(DAY_1);
  tab.answer(() => Promise.resolve(result(false)));
  tab.set({ listSynced: true });
  await tab.clock.advance(12 * HOUR);
  const pauses = () =>
    tab.runs.slice(1).map((run, i) => (run.at - (tab.runs[i]?.at ?? 0)) / MINUTE);
  expect(pauses().slice(0, 9)).toEqual([1, 2, 4, 8, 16, 32, 60, 60, 60]);

  // It completes; a failed send makes it run again, and that run fails: one minute again.
  tab.answer(() => Promise.resolve(result(true)));
  await tab.clock.advance(HOUR);
  tab.answer(() => Promise.resolve(result(false)));
  tab.set({ conversations: [{ outbox: [{ state: 'failed' }] }] });
  await tab.clock.advance(30 * SECOND);
  const failed = tab.runs.length;
  await tab.clock.advance(MINUTE);
  expect(tab.runs).toHaveLength(failed + 1);

  // The server refuses a digest request and names 20 minutes: longer than the pause of 2.
  tab.answer(() => Promise.resolve({ ...result(false), retryAfterMs: 20 * MINUTE }));
  await tab.clock.advance(2 * MINUTE);
  expect(tab.runs).toHaveLength(failed + 2);
  await tab.clock.advance(20 * MINUTE - SECOND);
  expect(tab.runs).toHaveLength(failed + 2);
  // It completes but was refused again: a failed send's re-run waits for the pause too.
  tab.answer(() => Promise.resolve({ ...result(true), retryAfterMs: 20 * MINUTE }));
  await tab.clock.advance(SECOND);
  expect(tab.runs).toHaveLength(failed + 3);
  tab.set({ conversations: [{ outbox: [] }] });
  await tab.clock.advance(20 * MINUTE - SECOND);
  expect(tab.runs).toHaveLength(failed + 3);
  await tab.clock.advance(SECOND);
  expect(tab.runs).toHaveLength(failed + 4);
  tab.stop();
});

test('silent on a node without the audit; starts when a later Welcome of the page announces it', async () => {
  const tab = rig(DAY_1 + 10 * HOUR);
  tab.set({ listSynced: true, limits: { lossAuditEnabled: false } });
  await tab.clock.advance(DAY_2 + 2 * HOUR - tab.clock.time); // past the next day's window
  expect(tab.runs).toHaveLength(0);
  expect(await tab.storage.kv.get(LOSS_AUDIT_MARK_KEY)).toBeUndefined();
  expect(tab.clock.pending()).toBe(0); // no retry loop, no timer left

  // A reconnect to a node that runs it (same page): the usual first run, then the day is done.
  tab.set({ connection: 'connecting', limits: { lossAuditEnabled: true } });
  tab.set({ connection: 'open' });
  await tab.clock.advance(3 * SECOND);
  expect(tab.runs).toHaveLength(1);

  // The next connection's node has it off again: the next day's run waits, quietly.
  tab.set({ limits: { lossAuditEnabled: false } });
  await tab.clock.advance(DAY_3 + 2 * HOUR - tab.clock.time);
  expect(tab.runs).toHaveLength(1);
  expect(tab.clock.pending()).toBe(0);

  // The core says it did nothing (the announcement went away just before the run): no failure.
  tab.answer(() =>
    Promise.resolve({ ...result(false), conversationsChecked: 0, requests: 0, disabled: true }),
  );
  tab.set({ limits: { lossAuditEnabled: true } });
  await tab.clock.advance(3 * SECOND);
  expect(tab.runs).toHaveLength(2);
  await tab.clock.advance(HOUR);
  expect(tab.runs).toHaveLength(2); // waits for a change, no retry
  expect(tab.clock.pending()).toBe(0);
  tab.stop();
});

test('once the schedule stops with its client, a report of a run still in flight never goes out', async () => {
  // The data layer stops the schedule before `shutdown` (sign-out, hand-over, out of date). An
  // aborted run sends no completion report (the core), but a request of it may still be under way
  // or follow (a digest request in flight, an `audit_mismatch` after its fill): the schedule's stop
  // closes the client's HTTP, so nothing of a stopped run reaches the server under the next
  // session's cookie. Any report stands in for those requests here.
  const requests: string[] = [];
  const services = {
    origin: 'http://localhost',
    fetch: (url: string) => {
      requests.push(url);
      return Promise.resolve(new Response(null, { status: 204 }));
    },
    auth: {
      getToken: () => Promise.resolve(undefined),
      checkSession: () => Promise.resolve({ status: 'unknown' }),
    },
  } as unknown as AppServices;
  const storage = new MemoryStorage();
  const client = createClient({
    session: {
      sessionId: '0193a2b4-0000-7000-8000-0000000000c3',
      userId: '0193a2b4-0000-7000-8000-0000000000a1',
      homeDomain: 'corp.example',
      displayName: 'Test User',
      isOrgAdmin: false,
    },
    services,
    storage,
  });
  const report = {
    kind: 'audit_completed' as const,
    message: 'loss audit completed',
    occurredAt: DAY_1,
    audit: { conversationsChecked: 0, mismatches: 0, failedOperations: 0 },
  };
  const stop = scheduleClientLossAudit({
    client,
    kv: storage.kv,
    sessionId: 'session-1',
    timers: new Clock(DAY_1),
    network: { online: true, subscribe: () => () => undefined },
    logger: noopLogger,
  });
  await client.opsApi.reportClientError(report);
  expect(requests).toHaveLength(1);

  stop();
  await expect(client.opsApi.reportClientError(report)).rejects.toThrow();
  expect(requests).toHaveLength(1);
});
