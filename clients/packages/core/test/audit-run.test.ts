import { describe, expect, it } from 'vitest';
import type { ChatApi } from '../src/api/client.js';
import { YankiApiError } from '../src/api/errors.js';
import type { OpsApi } from '../src/api/ops.js';
import type { AuditDigest, ClientErrorReport } from '../src/api/types.js';
import { MemoryStorage, noopLogger } from '../src/index.js';
import type { HttpFetch, StoredConversation } from '../src/index.js';
import type { SyncEngine } from '../src/sync/engine.js';
import { runLossAudit } from '../src/sync/auditRun.js';
import { auditDigest } from '../src/sync/lossAudit.js';
import { createChatHarness } from './chat-harness.js';

function conversation(n: number): StoredConversation {
  return {
    id: `0190f5b4-0000-7000-8000-0000000000c${n.toString()}`,
    synced: true,
    type: 'group',
    role: 'member',
    lastSeq: 10n,
    lastRev: 0n,
    lastReadSeq: 10n,
    visibleFromSeq: 1n,
    membersRev: 1n,
    historyFrontier: 0n,
    seqWatermark: 10n,
    revWatermark: 0n,
    seqApplied: [],
    revApplied: [],
    membersStale: false,
    heldSince: 1,
  };
}

describe('loss audit run', () => {
  it("stops at the server's 429 instead of asking once per conversation", async () => {
    const storage = new MemoryStorage();
    await storage.open();
    let asked = 0;
    const reports: ClientErrorReport[] = [];
    const engine = {
      conversations: () => [conversation(1), conversation(2), conversation(3)],
    } as unknown as SyncEngine;
    const api = {
      auditDigest: () => {
        asked += 1;
        return Promise.reject(
          new YankiApiError({ reason: 'http', status: 429, message: 'Too Many Requests' }),
        );
      },
    } as unknown as ChatApi;
    const ops: OpsApi = {
      reportClientError: (report) => {
        reports.push(report);
        return Promise.resolve();
      },
    };
    const result = await runLossAudit({
      engine,
      api,
      ops,
      kv: storage.kv,
      timers: { setTimeout: () => 0, clearTimeout: () => undefined, now: () => 1_780_000_000_000 },
      logger: noopLogger,
      failedOperations: () => 0,
      announced: () => true,
      client: { platform: 'desktop', appVersion: '1.2.3' },
    });
    expect(asked).toBe(1);
    expect(result).toMatchObject({
      budgetExhausted: true,
      conversationsChecked: 0,
      reported: true,
    });
    // The desktop application (`desktop` in `Hello`) is `windows` in the HTTP API's set.
    expect(reports).toMatchObject([
      { kind: 'audit_completed', platform: 'windows', appVersion: '1.2.3' },
    ]);
  });

  // `withdrawn`: a reconnect's Welcome stops announcing the audit while the run is under way.
  it.each(['aborted', 'withdrawn'] as const)(
    'a run that is %s sends no completion report and keeps nothing as checked',
    async (end) => {
      const storage = new MemoryStorage();
      await storage.open();
      const signal = { aborted: false };
      let announced = true;
      let asked = 0;
      const reports: ClientErrorReport[] = [];
      const engine = {
        conversations: () => [conversation(1), conversation(2)],
      } as unknown as SyncEngine;
      const api = {
        auditDigest: () => {
          asked += 1;
          // The client stops, or the node stops announcing, while the first request is out.
          if (end === 'aborted') signal.aborted = true;
          else announced = false;
          return Promise.reject(new Error('the client stopped'));
        },
      } as unknown as ChatApi;
      const ops: OpsApi = {
        reportClientError: (report) => {
          reports.push(report);
          return Promise.resolve();
        },
      };
      const result = await runLossAudit(
        {
          engine,
          api,
          ops,
          kv: storage.kv,
          timers: {
            setTimeout: () => 0,
            clearTimeout: () => undefined,
            now: () => 1_780_000_000_000,
          },
          logger: noopLogger,
          failedOperations: () => 0,
          announced: () => announced,
          client: { platform: 'web', appVersion: '1.2.3' },
        },
        { signal },
      );
      expect({ asked, reports, reported: result.reported, disabled: result.disabled }).toEqual({
        asked: 1,
        reports: [],
        reported: false,
        disabled: end === 'withdrawn',
      });
      // The request counts against the day's budget; no conversation is marked as checked.
      expect(JSON.parse((await storage.kv.get('yanki.audit.v1')) ?? '{}')).toMatchObject({
        requests: 1,
        checked: {},
      });
    },
  );
});

/**
 * Two conversations whose digest never matches: the first is a real loss, the second was removed
 * and added back without its history after the run's first `/sync` (only a later one tells).
 */
describe('a loss audit difference that lasts', () => {
  const unavailable = new YankiApiError({ reason: 'http', status: 503, message: 'Unavailable' });
  const refused = (retryAfterMs?: number) =>
    new YankiApiError({ reason: 'http', status: 429, message: 'Too Many Requests', retryAfterMs });
  const run = async (
    syncs: readonly boolean[],
    options: {
      /** An earlier run's store. */
      storage?: MemoryStorage;
      /** Whether the digest answers (otherwise 503), or what its n-th answer is (from 1). */
      digests?:
        boolean | ((n: number, from: bigint, to: bigint) => YankiApiError | Partial<AuditDigest>);
      /** `W` of the first conversation. */
      watermark?: bigint;
      /** What else the first conversation became since an earlier run; `null`: the user left it. */
      first?: Partial<StoredConversation> | null;
      /** What the usual fill makes of the first conversation. */
      filled?: Partial<StoredConversation>;
      /** What the n-th `/sync` makes of the first conversation. */
      synced?: readonly (Partial<StoredConversation> | undefined)[];
      /** Whether the completion report is taken. */
      delivered?: boolean;
      /** Whether the reports of mismatches are taken. */
      told?: boolean;
      /** The announcement is withdrawn during this `/sync`. */
      withdrawnAt?: number;
    } = {},
  ) => {
    const storage = options.storage ?? new MemoryStorage();
    await storage.open();
    const watermark = options.watermark ?? 10n;
    const rows = [conversation(2)];
    const change = (to: Partial<StoredConversation> | undefined) => {
      const at = rows.findIndex((c) => c.id === conversation(1).id);
      const row = rows[at];
      if (row !== undefined && to !== undefined) rows[at] = { ...row, ...to };
    };
    if (options.first !== null)
      rows.unshift({
        ...conversation(1),
        lastSeq: watermark,
        seqWatermark: watermark,
        ...options.first,
      });
    const ranges: string[] = [];
    const reports: ClientErrorReport[] = [];
    const left = [...syncs];
    let asked = 0;
    let announced = true;
    const engine = {
      conversations: () => rows,
      conversation: (id: string) => rows.find((c) => c.id === id),
      listMessages: () => Promise.resolve([]),
      fillNow: (id: string) => {
        if (id === conversation(1).id) change(options.filled);
        return Promise.resolve();
      },
      reconcile: () => {
        asked += 1;
        if (asked === options.withdrawnAt) announced = false;
        const ok = left.shift() ?? false;
        if (ok) change(options.synced?.[asked - 1]);
        if (ok && asked === 2)
          rows[rows.length - 1] = {
            ...conversation(2),
            visibleFromSeq: 11n,
            historyFrontier: 10n,
            heldSince: 2,
          };
        return Promise.resolve(ok);
      },
    } as unknown as SyncEngine;
    const api = {
      auditDigest: (_id: string, fromSeq: bigint, toSeq: bigint) => {
        ranges.push(`${fromSeq.toString()}-${toSeq.toString()}`);
        const answer =
          typeof options.digests === 'function'
            ? options.digests(ranges.length, fromSeq, toSeq)
            : options.digests === false
              ? unavailable
              : { lastRev: 0n };
        return answer instanceof Error
          ? Promise.reject(answer)
          : Promise.resolve({ fromSeq, toSeq, count: 3, lastRev: 0n, digest: 'other', ...answer });
      },
    } as unknown as ChatApi;
    const result = await runLossAudit({
      engine,
      api,
      ops: {
        reportClientError: (report) => {
          if (options[report.kind === 'audit_completed' ? 'delivered' : 'told'] === false)
            return Promise.reject(new Error('Unavailable'));
          reports.push(report);
          return Promise.resolve();
        },
      },
      kv: storage.kv,
      timers: { setTimeout: () => 0, clearTimeout: () => undefined, now: () => 1_780_000_000_000 },
      logger: noopLogger,
      failedOperations: () => 0,
      announced: () => announced,
      client: { platform: 'web', appVersion: '1.2.3' },
    });
    const state = JSON.parse((await storage.kv.get('yanki.audit.v1')) ?? '{}') as {
      checked: Record<string, string>;
      open: Record<string, unknown>;
    };
    return {
      syncs: asked,
      mismatches: result.mismatches,
      checked: Object.keys(state.checked),
      open: Object.keys(state.open),
      reports: reports.map((report) => report.kind),
      sent: reports.filter((report) => report.kind === 'audit_mismatch'),
      ranges,
      retryAfterMs: result.retryAfterMs,
    };
  };
  /** Digests that match (the fake client holds no row) but for the ranges with one of `seqs`. */
  const missing =
    (...seqs: bigint[]) =>
    (_: number, from: bigint, to: bigint): Partial<AuditDigest> =>
      seqs.some((seq) => seq >= from && seq <= to) ? {} : { digest: auditDigest([]) };
  const outcome = async (...args: Parameters<typeof run>) => {
    const { syncs, mismatches, checked, reports } = await run(...args);
    return { syncs, mismatches, checked, reports };
  };

  it('is reported when a /sync after its answers does not explain it', async () => {
    expect(await outcome([true, true])).toEqual({
      syncs: 2,
      mismatches: 1,
      checked: [conversation(1).id],
      reports: ['audit_mismatch', 'audit_completed'],
    });
  });

  it('leaves the run without its completion report when that /sync failed', async () => {
    expect(await outcome([true, false])).toEqual({
      syncs: 2,
      mismatches: 0,
      checked: [],
      reports: [],
    });
  });

  // `/sync` failed in the first run, or its completion report (the only one that counts the
  // mismatch) was not delivered: a later run that cannot ask again must not say the day is clean.
  // A mismatch the first run sent is counted again but not sent again.
  it.each([
    ['undecided', [true, false], true, ['audit_mismatch', 'audit_completed']],
    ['a mismatch whose count was not delivered', [true, true], false, ['audit_completed']],
  ] as const)('holds back every completion report while it is %s', async (...args) => {
    const [, syncs, delivered, last] = args;
    const storage = new MemoryStorage();
    await run(syncs, { storage, delivered });
    expect(await run([], { storage, digests: false })).toMatchObject({ checked: [], reports: [] });
    expect(await run([true, true], { storage })).toMatchObject({
      mismatches: 1,
      reports: last,
    });
    // Judged and counted: nothing is left that would hold back the next one.
    expect(await run([], { storage, digests: false })).toMatchObject({
      mismatches: 0,
      reports: ['audit_completed'],
    });
  });

  // The first answer differs while caught up, the second check cannot be made: undecided, so no run
  // says the day is clean until the difference was judged. Every other digest matches nothing here
  // either way: the second conversation's request fails too, and alone would not hold a run back.
  it.each([
    ['failed', () => unavailable, undefined],
    ['was refused with a pause', () => refused(43_200), 43_200],
    ['was refused without one', () => refused(), 3_600_000],
    ['found the client behind', () => ({ lastRev: 1n }), undefined],
  ] as const)('is undecided when its second check %s', async (_, second, retryAfterMs) => {
    const storage = new MemoryStorage();
    const digests = (n: number) => (n === 1 ? { lastRev: 0n } : second());
    expect(await run([true], { storage, digests })).toMatchObject({
      mismatches: 0,
      checked: [],
      reports: [],
      retryAfterMs,
    });
    expect(await run([], { storage, digests: false })).toMatchObject({ reports: [] });
    expect(await run([true, true], { storage })).toMatchObject({
      reports: ['audit_mismatch', 'audit_completed'],
    });
  });

  const ranges = ['1-1000', '1001-2000', '2001-3000', '3001-4000', '4001-5000'];

  it('is asked for again over its own range, then over all that came since', async () => {
    const storage = new MemoryStorage();
    await run([true, false], { storage });
    const later = { storage, watermark: 5_000n };
    // It healed; a message lost since is found by the same run.
    expect(await run([true, true], { ...later, digests: missing(4_500n) })).toMatchObject({
      ranges: [...ranges, '4001-5000', '1-10'],
      mismatches: 1,
      reports: ['audit_mismatch', 'audit_completed'],
    });
    expect((await run([], { ...later, digests: missing() })).ranges).toEqual([]);
  });

  it('that is a mismatch does not hide a later one', async () => {
    const storage = new MemoryStorage();
    await run([true, false], { storage });
    const digests = missing(500n, 4_500n);
    expect(await run([true, true, true], { storage, watermark: 5_000n, digests })).toMatchObject({
      mismatches: 1,
      reports: ['audit_mismatch', 'audit_mismatch', 'audit_completed'],
    });
  });

  it('holds back the completion report until what came since was compared', async () => {
    const storage = new MemoryStorage();
    await run([true, false], { storage });
    const later = { storage, watermark: 5_000n };
    const match = missing();
    const digests = (n: number, from: bigint, to: bigint) =>
      n === 2 ? refused() : match(n, from, to);
    expect(await run([true], { ...later, digests })).toMatchObject({
      ranges: ranges.slice(0, 2),
      reports: [],
    });
    expect(await run([true], { ...later, digests: match })).toMatchObject({
      ranges: [...ranges.slice(1), '1-10'],
      reports: ['audit_completed'],
    });
  });

  // One mismatch and one conversation that stays undecided: every retry finds the first again.
  it('is sent once while another conversation holds the completion report back', async () => {
    const storage = new MemoryStorage();
    const seen: string[][] = [];
    // The second conversation's requests (the third and fourth) find the client behind.
    const digests = (n: number) => ({ lastRev: n > 2 ? 1n : 0n });
    await run([true, false], { storage });
    for (let i = 0; i < 3; i += 1)
      seen.push((await run([true, true], { storage, digests })).reports);
    expect(seen).toEqual([['audit_mismatch'], [], []]);
  });

  // SC-4: the client skipped a gap of more than 500 messages before a later run could judge it.
  const jumped = { historyFrontier: 900n, lastSeq: 1_000n, seqWatermark: 1_000n };
  const unjudged = {
    message: 'loss audit difference could not be judged: its range left the held history',
    context: { fromSeq: '1', toSeq: '10' },
  };

  it('is reported once as not judged, and closed, when a skip passed its range', async () => {
    const storage = new MemoryStorage();
    const digests = missing();
    await run([true, false], { storage });
    // Its /sync fails, then its completion report: counted in each run, sent in the first it can.
    expect(await run([false], { storage, digests, first: jumped })).toMatchObject({ reports: [] });
    const second = await run([true], { storage, digests, first: jumped, delivered: false });
    expect(second).toMatchObject({ sent: [unjudged], mismatches: 1, open: [conversation(1).id] });
    const third = await run([true], { storage, digests, first: jumped });
    // What is still held is compared as usual.
    expect(third).toMatchObject({
      ranges: ['901-1000'],
      mismatches: 1,
      open: [],
      reports: ['audit_completed'],
    });
    expect(await run([], { storage, digests, first: jumped })).toMatchObject({
      ranges: [],
      mismatches: 0,
      reports: ['audit_completed'],
    });
  });

  it('is reported as not judged when the fill of its own run made the skip', async () => {
    expect(
      await run([true, true, true], {
        digests: (n) => (n === 1 ? {} : missing()(n, 1n, 1n)),
        filled: jumped,
      }),
    ).toMatchObject({
      sent: [unjudged],
      mismatches: 1,
      open: [],
      ranges: ['1-10', '1-10', '1-10', '901-1000'],
    });
  });

  // What is held above the skip differs too, and its second check fails: the day is not clean yet.
  it.each([
    ['the fill of its own run', { filled: jumped }],
    ['the /sync before the report', { synced: [undefined, jumped] }],
  ])('holds the run back for what is held above a skip made by %s', async (_, change) => {
    const storage = new MemoryStorage();
    const digests = (n: number, from: bigint) =>
      n === 5 ? unavailable : n <= 2 || from === 901n ? {} : { digest: auditDigest([]) };
    // The newest seq is known from an earlier /sync: the conversation's mark does not change.
    const first = { lastSeq: 1_000n };
    expect(await run([true, true, true], { storage, digests, first, ...change })).toMatchObject({
      ranges: ['1-10', '1-10', '1-10', '901-1000', '901-1000'],
      sent: [unjudged],
      reports: ['audit_mismatch'],
      open: [conversation(1).id],
    });
    const later = { storage, digests: missing(950n), first: jumped };
    expect(await run([true, true, true], later)).toMatchObject({
      sent: [{ context: { fromSeq: '901', toSeq: '1000' } }],
      reports: ['audit_mismatch', 'audit_completed'],
      open: [],
    });
  });

  // The day's reports are remembered by range: one that a skip took away later is not hidden by an
  // earlier one from the same first seq, and none is sent twice.
  it('is reported when it follows a mismatch sent on the same day', async () => {
    const storage = new MemoryStorage();
    const undelivered = { storage, delivered: false };
    // A mismatch in 1-10; the skip that takes it away tells nothing new.
    expect((await run([true, true], undelivered)).sent).toHaveLength(1);
    for (let i = 0; i < 2; i += 1) {
      let asked = 0; // for 901-1000: the first answer differs, the second check fails
      const digests = (_: number, from: bigint) =>
        from !== 901n ? { digest: auditDigest([]) } : (asked += 1) === 2 ? unavailable : {};
      const retry = await run([true, true], { ...undelivered, digests, first: jumped });
      expect(retry).toMatchObject({ mismatches: 1, sent: [], open: [conversation(1).id] });
      expect(asked).toBe(2);
    }
    // The difference in 901-1000 stayed undecided, and a second skip takes it away too.
    const again = { historyFrontier: 1_900n, lastSeq: 2_000n, seqWatermark: 2_000n };
    const second = { ...undelivered, digests: missing(), first: again };
    expect((await run([true], second)).sent).toMatchObject([
      { message: unjudged.message, context: { fromSeq: '1', toSeq: '1000' } },
    ]);
    expect(await run([true], { ...second, delivered: true })).toMatchObject({
      sent: [],
      mismatches: 1,
      open: [],
    });
  });

  // The completion report closes the conversation: alone it would leave the operator a count without
  // a range.
  it.each([
    ['a mismatch', [], {}],
    ['one that could not be judged', [true, false], { digests: missing(), first: jumped }],
  ] as const)(
    'holds the completion report back while %s was refused',
    async (_, before, change) => {
      const storage = new MemoryStorage();
      if (before.length > 0) await run(before, { storage });
      const later = { storage, ...change };
      expect(await run([true, true], { ...later, told: false })).toMatchObject({
        mismatches: 1,
        reports: [],
        open: [conversation(1).id],
      });
      expect(await run([true, true], later)).toMatchObject({
        mismatches: 1,
        reports: ['audit_mismatch', 'audit_completed'],
        open: [],
      });
      expect(await run([true, true], { ...later, digests: missing() })).toMatchObject({
        mismatches: 0,
        reports: ['audit_completed'],
      });
    },
  );

  it.each([
    ['a /sync reset it, also when a skip followed', { first: { ...jumped, heldSince: 2 } }],
    ['the /sync before the report resets it', { first: jumped, synced: [{ heldSince: 2 }] }],
    ['the user left', { first: null }],
  ])('is closed silently when %s', async (_, change) => {
    const storage = new MemoryStorage();
    await run([true, false], { storage });
    expect(await run([true], { storage, digests: missing(), ...change })).toMatchObject({
      mismatches: 0,
      open: [],
      reports: ['audit_completed'],
    });
  });

  it('is not claimed for a skipped conversation whose answers were all overtaken', async () => {
    const storage = new MemoryStorage();
    await storage.open();
    const open = { [conversation(1).id]: { from: '1', since: 1 } };
    await storage.kv.set('yanki.audit.v1', JSON.stringify({ open }));
    expect(await run([], { storage, digests: missing(), first: jumped })).toMatchObject({
      open: [],
      reports: ['audit_completed'],
    });
  });

  // The same conversation, then a difference in what is still held whose second check fails: only
  // that range is in question.
  it('is not claimed for the skipped part when what is still held differs', async () => {
    const storage = new MemoryStorage();
    await storage.open();
    const open = { [conversation(1).id]: { from: '1', since: 1 } };
    await storage.kv.set('yanki.audit.v1', JSON.stringify({ open }));
    const digests = (n: number) => (n === 1 ? {} : unavailable);
    expect(await run([true], { storage, digests, first: jumped })).toMatchObject({
      open: [conversation(1).id],
      reports: [],
    });
    expect(await run([true], { storage, digests: missing(), first: jumped })).toMatchObject({
      ranges: ['901-1000', '1-10'],
      mismatches: 0,
      open: [],
      reports: ['audit_completed'],
    });
  });

  it('is not reported when the node stops announcing the audit during that /sync', async () => {
    expect(await run([true, true], { withdrawnAt: 2 })).toMatchObject({
      syncs: 2,
      checked: [],
      reports: [],
    });
  });
});

/** A synced client on a fake node with one group that has a message; the audit run's result. */
async function auditOn(lossAuditEnabled: boolean) {
  const h = createChatHarness({ lossAuditEnabled });
  try {
    const bob = h.server.addUser('bob');
    const group = h.server.createGroup(bob, [h.userId]);
    await h.start();
    for (let i = 0; i < 60 && !h.client.store.getState().listSynced; i += 1) await h.advance(500);
    // Delivered live, so the client holds it (a seq above its history frontier) and can compare.
    h.server.actor(bob).send(group, 'hello');
    for (let i = 0; i < 20 && h.client.engine.conversation(group)?.seqWatermark !== 1n; i += 1)
      await h.advance(250);
    expect(h.client.engine.conversation(group)?.seqWatermark).toBe(1n);
    const state = { done: false };
    const run = h.client.runLossAudit().finally(() => {
      state.done = true;
    });
    for (let i = 0; i < 60 && !state.done; i += 1) await h.advance(i < 10 ? 0 : 1_000);
    const result = await run;
    return {
      result,
      reports: h.clientErrors.map((report) => report.kind),
      sent: h.clientErrors.map(({ kind, platform, appVersion }) => ({
        kind,
        platform,
        appVersion,
      })),
    };
  } finally {
    h.dispose();
  }
}

/**
 * Runs of a synced client whose group holds two messages. In each run the first `overtaken` digest
 * answers are overtaken by an edit (the client holds it before it reads the answer), and `differs`
 * makes every answer a real difference.
 */
async function auditOvertaken(
  runs: readonly { overtaken: number; differs?: boolean }[],
): Promise<unknown[]> {
  const h = createChatHarness();
  try {
    const bob = h.server.actor(h.server.addUser('bob'));
    const group = h.server.createGroup(bob.userId, [h.userId]);
    await h.start();
    for (let i = 0; i < 60 && !h.client.store.getState().listSynced; i += 1) await h.advance(500);
    const { id } = bob.send(group, 'hello');
    bob.send(group, 'again');
    for (let i = 0; i < 20 && h.client.engine.conversation(group)?.seqWatermark !== 2n; i += 1)
      await h.advance(250);

    const serve = h.server.fetch.bind(h.server);
    let left = 0;
    let differs = false;
    let edits = 0;
    (h.server as { fetch: HttpFetch }).fetch = async (url, init) => {
      const response = await serve(url, init);
      if (!new URL(url).pathname.endsWith('/audit')) return response;
      const text = await response.text();
      if (left > 0) {
        left -= 1;
        edits += 1;
        bob.edit(group, id, `edit ${edits.toString()}`);
        const rev = BigInt(edits);
        for (let i = 0; i < 50 && h.client.engine.conversation(group)?.lastRev !== rev; i += 1)
          await h.settle();
        expect(h.client.engine.conversation(group)?.lastRev).toBe(rev);
      }
      const body = JSON.parse(text) as Record<string, unknown>;
      return {
        ...response,
        status: 200,
        headers: { get: () => null },
        text: () =>
          Promise.resolve(JSON.stringify(differs ? { ...body, digest: '0'.repeat(64) } : body)),
      };
    };
    const seen: unknown[] = [];
    for (const { overtaken, differs: other } of runs) {
      left = overtaken;
      differs = other ?? false;
      const before = h.clientErrors.length;
      const state = { done: false };
      const run = h.client.runLossAudit().finally(() => {
        state.done = true;
      });
      for (let i = 0; i < 60 && !state.done; i += 1) await h.advance(i < 10 ? 0 : 1_000);
      const { requests } = await run;
      seen.push({
        requests,
        reports: h.clientErrors.slice(before).map((report) => report.kind),
      });
    }
    return seen;
  } finally {
    h.dispose();
  }
}

// T12, the fourth condition: an edit applied while the answer was on its way makes the local rows
// newer than the answer, which is no loss.
describe('a loss audit whose answers are overtaken by a change', () => {
  it('asks again at most twice, and what it can compare then decides', async () => {
    expect(await auditOvertaken([{ overtaken: 2 }])).toEqual([
      { requests: 3, reports: ['audit_completed'] },
    ]);
    expect(await auditOvertaken([{ overtaken: 2, differs: true }])).toEqual([
      { requests: 4, reports: ['audit_mismatch', 'audit_completed'] },
    ]);
  });

  it('is undecided when every answer was overtaken; a later run judges it', async () => {
    expect(
      await auditOvertaken([{ overtaken: 9 }, { overtaken: 9 }, { overtaken: 0, differs: true }]),
    ).toEqual([
      { requests: 3, reports: [] },
      { requests: 3, reports: [] },
      { requests: 2, reports: ['audit_mismatch', 'audit_completed'] },
    ]);
  });
});

// SC-4 through the real engine: what tells the skip from a reset is in the client's own row.
it.each([
  ['a skip', false, ['audit_mismatch', 'audit_completed']],
  ['a reset by /sync and then a skip', true, ['audit_completed']],
] as const)('an undecided difference after %s', async (_, reset, reports) => {
  const h = createChatHarness();
  try {
    const bob = h.server.actor(h.server.addUser('bob'));
    const group = h.server.createGroup(bob.userId, [h.userId]);
    const row = () => h.client.engine.conversation(group);
    const until = async (seq: bigint) => {
      for (let i = 0; i < 240 && row()?.seqWatermark !== seq; i += 1) await h.advance(500);
      expect(row()?.seqWatermark).toBe(seq);
    };
    const audit = async () => {
      const state = { done: false };
      const run = h.client.runLossAudit().finally(() => {
        state.done = true;
      });
      for (let i = 0; i < 60 && !state.done; i += 1) await h.advance(i < 10 ? 0 : 1_000);
      await run;
    };
    await h.start();
    for (let i = 0; i < 60 && !h.client.store.getState().listSynced; i += 1) await h.advance(500);
    bob.send(group, 'hello');
    await until(1n);

    const serve = h.server.fetch.bind(h.server);
    let asked = 0;
    (h.server as { fetch: HttpFetch }).fetch = async (url, init) => {
      const response = await serve(url, init);
      if (!new URL(url).pathname.endsWith('/audit')) return response;
      asked += 1;
      if (asked > 2) return response;
      // The first answer differs, the second check fails.
      const body = JSON.parse(await response.text()) as Record<string, unknown>;
      const text = JSON.stringify({ ...body, digest: '0'.repeat(64) });
      return {
        status: asked === 1 ? 200 : 503,
        headers: { get: () => null },
        text: () => Promise.resolve(text),
      };
    };
    await audit();
    expect(h.clientErrors).toEqual([]);

    if (reset) {
      h.server.reference.lineage = 'after-restore';
      const done = h.client.reconcile();
      await h.advance(5_000);
      await done;
      expect(row()?.historyFrontier).toBe(1n);
    }
    h.server.dropClients();
    for (let i = 0; i < 700; i += 1) bob.send(group, 'later');
    await h.crash();
    await until(701n);
    expect(row()?.historyFrontier).toBeGreaterThan(100n);
    await audit();
    expect(h.clientErrors.map((report) => report.kind)).toEqual(reports);
  } finally {
    h.dispose();
  }
});

// P17 (c), T12: on a node that did not announce the audit, a client of the core that calls the
// audit sends nothing: no digest request, no completion report. Through the real client, so the
// wiring of the announcement is pinned with the rule; the same setup on a node that announces it
// audits, so the first half cannot pass for another reason.
it('a node without the loss audit receives no digest request and no report', async () => {
  const off = await auditOn(false);
  expect({
    disabled: off.result.disabled,
    requests: off.result.requests,
    reports: off.reports,
  }).toEqual({ disabled: true, requests: 0, reports: [] });

  const on = await auditOn(true);
  expect({
    disabled: on.result.disabled,
    requests: on.result.requests,
    checked: on.result.conversationsChecked,
    reports: on.reports,
  }).toEqual({ disabled: false, requests: 1, checked: 1, reports: ['audit_completed'] });
  // The completion names the client's platform and version (the harness's `Hello.client`): the
  // server keeps them in the session-day's row, which showed "unknown" without them.
  expect(on.sent).toEqual([{ kind: 'audit_completed', platform: 'web', appVersion: '0.1.0' }]);
});
