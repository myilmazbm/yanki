import { findFixturesRoot, loadFlowFixtures } from '@yanki/test-utils';
import { describe, expect, it } from 'vitest';
import { CLIENT_FEATURE_LEVEL } from '../src/index.js';
import type { StoredConversation } from '../src/index.js';
import { runClientFlow } from './flow-client-runner.js';
import type { FlowRun } from './flow-client-runner.js';

/**
 * The M2 flows (`api/fixtures/chat`) replayed by the real chat client as each flow's
 * `clientActor`. Flows without one are server-side only and listed as skipped. After a flow,
 * a few of them also pin the state the client must have reached.
 *
 * Flows of a higher `featureLevel` (docs/protocol.md "M3 ekleri") wait for the client package
 * that supports that level and are listed as skipped with its name.
 */
const WAITING_PACKAGE = 'm3-client-engine';
const flows = loadFlowFixtures(findFixturesRoot()).filter((flow) => flow.format === 2);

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

describe('M2 flows, client side', () => {
  for (const flow of flows) {
    if (flow.featureLevel > CLIENT_FEATURE_LEVEL) {
      it.skip(`${flow.name} (waiting for ${WAITING_PACKAGE})`, () => undefined);
      continue;
    }
    if (flow.clientActor === undefined) {
      it.skip(`${flow.name} (server-side only)`, () => undefined);
      continue;
    }
    it(flow.name, async () => {
      const run = await runClientFlow(flow, inspections[flow.name]);
      expect(run.executed).toBeGreaterThan(0);
    });
  }

  it('finds the flows', () => {
    expect(
      flows.filter(
        (flow) => flow.clientActor !== undefined && flow.featureLevel <= CLIENT_FEATURE_LEVEL,
      ).length,
    ).toBeGreaterThanOrEqual(15);
  });
});
