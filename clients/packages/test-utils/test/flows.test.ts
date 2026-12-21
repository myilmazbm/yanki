import { describe, expect, it } from 'vitest';
import {
  findFixturesRoot,
  loadContractLock,
  loadFlowFixtures,
  lockPath,
  REFERENCE_FEATURE_LEVEL,
  referenceFlowTarget,
  runFlow,
} from '../src/index.js';

/**
 * Every golden flow — the nine v1 files of `api/fixtures/ws`, normalised, and the files of
 * `api/fixtures/chat` (M2 to M5, the calls and meetings included) — parses with the v2 parser and
 * runs once against the reference server (docs/protocol.md "Koşucular", "M3 ekleri", "M4 ekleri",
 * "M5 ekleri"). The reference server implements the feature level `REFERENCE_FEATURE_LEVEL` says
 * (the highest a flow names today). A fixture that the reference server cannot execute is either
 * wrong or describes behaviour the protocol text does not define.
 *
 * Not run here: `serverReplay: false` flows (only the client runner replays them), `internal_`
 * flows (they test the real host's sequencer, which the reference server does not have), and
 * flows above the level the reference server implements (none today). A flow is served at its own
 * level (`ReferenceServer.forFlow`): an M3 flow meets a node that announces 3.
 */
const root = findFixturesRoot();
const flows = loadFlowFixtures(root);

describe('golden flows against the reference server', () => {
  it('finds both fixture directories', () => {
    expect(root).not.toBeNull();
    expect(flows.filter((f) => f.format === 1).length).toBe(9);
    expect(flows.filter((f) => f.format === 2).length).toBeGreaterThan(0);
  });

  it('skips no frozen flow that both runners must run for its level', () => {
    // A frozen flow the server replays runs on the reference server too; were the reference
    // server's level ever lowered (or a frozen flow above it), the loop below would skip it and
    // stay green. The lock names what is frozen (closing audit, line 1).
    const fixturesRoot = root ?? '';
    const lock = loadContractLock(fixturesRoot);
    const byPath = new Map(flows.map((flow) => [lockPath(fixturesRoot, flow), flow]));
    const skipped: string[] = [];
    for (const path of Object.keys(lock.flows)) {
      const flow = byPath.get(path);
      expect(flow, `frozen flow ${path} is not among the loaded flows`).toBeDefined();
      if (flow === undefined || !flow.serverReplay || flow.name.startsWith('internal_')) continue;
      if (flow.featureLevel > REFERENCE_FEATURE_LEVEL) skipped.push(path);
    }
    expect(skipped).toEqual([]);
  });

  for (const flow of flows) {
    const label = `runs ${flow.format === 1 ? 'ws' : 'chat'}/${flow.name}`;
    if (!flow.serverReplay) {
      it.skip(`${label} (client-only)`, () => undefined);
    } else if (flow.name.startsWith('internal_')) {
      it.skip(`${label} (internal: needs the real host's sequencer)`, () => undefined);
    } else if (flow.featureLevel > REFERENCE_FEATURE_LEVEL) {
      it.skip(`${label} (above the level the reference server implements, ${REFERENCE_FEATURE_LEVEL.toString()})`, () =>
        undefined);
    } else {
      it(label, async () => {
        const result = await runFlow(flow, referenceFlowTarget());
        expect(result.steps).toBe(flow.steps.length);
      });
    }
  }
});
