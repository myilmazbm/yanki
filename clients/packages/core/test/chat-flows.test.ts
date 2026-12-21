import {
  clientFlowGate,
  findFixturesRoot,
  frozenClientOnlyFlows,
  loadContractLock,
  loadFlowFixtures,
} from '@yanki/test-utils';
import { describe, expect, it } from 'vitest';
import { CLIENT_FEATURE_LEVEL } from '../src/index.js';
import type { StoredConversation } from '../src/index.js';
import { runClientFlow } from './flow-client-runner.js';
import type { FlowRun } from './flow-client-runner.js';

/**
 * The flows of the contract (`api/fixtures/chat`, M2 to M5) replayed by the real chat client as
 * each flow's `clientActor` (docs/protocol.md "Koşucular", "M3 ekleri", "M4 ekleri", "M5 ekleri").
 * Flows without one are server-side only and listed as skipped: the M5 flows (calls, meetings,
 * push) have none today. After a flow, a few of them also pin the state the
 * client must have reached.
 *
 * The last test is the client half of the v1 freeze (`api/fixtures/v1.lock.json`, T15): every
 * frozen flow that no server runner replays (`serverReplay: false`) must be registered here as a
 * test that runs, not a skipped one, and must have run to its end in this file's run.
 */
const fixturesRoot = findFixturesRoot();
const allFlows = loadFlowFixtures(fixturesRoot);
const flows = allFlows.filter((flow) => flow.format === 2);

/** Flow name → how this file registered it: `run`, or why it is skipped. */
const registered = new Map<string, string>();
/** Flows whose test ran to its end (the inspection included). */
const completed = new Set<string>();

async function conversation(run: FlowRun, name: string): Promise<StoredConversation> {
  const id = run.conversations.get(name) ?? '';
  const row = await run.storage.getConversation(id);
  if (row === undefined) throw new Error(`no conversation ${name}`);
  return row;
}

async function bodies(run: FlowRun, name: string): Promise<string[]> {
  const id = run.conversations.get(name) ?? '';
  return (await run.storage.listMessages(id, { limit: 10_000 })).map((m) => m.body);
}

const inspections: Record<string, (run: FlowRun) => Promise<void>> = {
  async resume_replay_300(run) {
    expect((await conversation(run, 'c1')).seqWatermark).toBe(300n);
    expect(await bodies(run, 'c1')).toHaveLength(300);
  },
  async resume_since_rev(run) {
    const c1 = await conversation(run, 'c1');
    expect([c1.seqWatermark, c1.revWatermark]).toEqual([5n, 2n]);
  },
  async resume_live_gate(run) {
    expect((await conversation(run, 'c1')).seqWatermark).toBe(5n);
  },
  async resume_live_gate_after_bound(run) {
    expect((await conversation(run, 'c1')).seqWatermark).toBe(4n);
    const c2 = await conversation(run, 'c2');
    expect([c2.seqWatermark, c2.revWatermark]).toEqual([3n, 1n]);
  },
  async resume_buffer_overflow(run) {
    // The live seq 6 waited above the hole until the HTTP page filled 1–5.
    expect((await conversation(run, 'c1')).seqWatermark).toBe(6n);
    expect((await conversation(run, 'c2')).seqWatermark).toBe(2n);
  },
  async resume_total_cap(run) {
    expect((await conversation(run, 'cd')).seqWatermark).toBe(460n);
    expect((await conversation(run, 'ce')).seqWatermark).toBe(0n);
  },
  async visibility_watermark(run) {
    // A change below the visibility frontier never locks the rev watermark.
    const c1 = await conversation(run, 'c1');
    expect([c1.historyFrontier, c1.seqWatermark, c1.revWatermark]).toEqual([5n, 7n, 2n]);
    expect(c1.revApplied).toEqual([]);
  },
  async send_ack_fanout(run) {
    expect(await bodies(run, 'c1')).toEqual(['Merhaba']);
    expect(await run.storage.listOutbox()).toEqual([]);
    expect((await conversation(run, 'c1')).lastReadSeq).toBe(1n);
  },
  async send_duplicate_rebroadcast(run) {
    // The rebroadcast of the duplicate is de-duplicated; the original wins.
    expect(await bodies(run, 'c1')).toEqual(['ilk']);
  },
  async rate_limited(run) {
    expect(await bodies(run, 'c1')).toEqual(['mesaj 1', 'mesaj 2']);
    expect((await run.storage.listOutbox()).map((e) => [e.body, e.state])).toEqual([
      ['mesaj 3', 'pending'],
    ]);
  },
};

describe('contract flows, client side', () => {
  for (const flow of flows) {
    const gate = clientFlowGate(flow, CLIENT_FEATURE_LEVEL);
    if (!gate.run) {
      registered.set(flow.name, `skipped (${gate.reason})`);
      it.skip(`${flow.name} (${gate.reason})`, () => undefined);
      continue;
    }
    registered.set(flow.name, 'run');
    it(flow.name, async () => {
      const run = await runClientFlow(flow, inspections[flow.name]);
      expect(run.executed).toBeGreaterThan(0);
      completed.add(flow.name);
    });
  }

  it('finds the flows', () => {
    expect(
      flows.filter(
        (flow) => flow.clientActor !== undefined && flow.featureLevel <= CLIENT_FEATURE_LEVEL,
      ).length,
    ).toBeGreaterThanOrEqual(40);
  });

  // Declared last: the tests of a file run in order, so every flow above has run when this does.
  it('runs every frozen client-only flow of the v1 lock', () => {
    if (fixturesRoot === null) throw new Error('api/fixtures was not found');
    const frozen = frozenClientOnlyFlows(loadContractLock(fixturesRoot), fixturesRoot, allFlows);
    expect(frozen.length).toBeGreaterThan(0);
    const problems = frozen.flatMap((flow) => {
      const state = registered.get(flow.name);
      if (state === undefined) return [`${flow.name}: not registered by this harness`];
      if (state !== 'run') return [`${flow.name}: ${state}`];
      if (!completed.has(flow.name)) return [`${flow.name}: registered but did not run to its end`];
      return [];
    });
    expect(problems).toEqual([]);
  });
});
