import { describe, expect, it } from 'vitest';
import {
  findFixturesRoot,
  loadFlowFixtures,
  REFERENCE_FEATURE_LEVEL,
  referenceFlowTarget,
  runFlow,
} from '../src/index.js';

/**
 * Every golden flow — the nine v1 files of `api/fixtures/ws`, normalised, and the files of
 * `api/fixtures/chat` (M2 and M3) — parses with the v2 parser and runs once against the reference
 * server (docs/protocol.md "Koşucular", "M3 ekleri"). The reference server implements feature
 * level 3. A fixture that the reference server cannot execute is either wrong or describes
 * behaviour the protocol text does not define.
 *
 * Not run here: `serverReplay: false` flows (only the client runner replays them), `internal_`
 * flows (they test the real host's sequencer, which the reference server does not have), and (M4)
 * flows above the level the reference server implements: they wait for m4-client-core-files,
 * which brings the reference server's uploads and raises `REFERENCE_FEATURE_LEVEL`. A flow is
 * served at its own level (`ReferenceServer.forFlow`).
 */
const root = findFixturesRoot();
const flows = loadFlowFixtures(root);

describe('golden flows against the reference server', () => {
  it('finds both fixture directories', () => {
    expect(root).not.toBeNull();
    expect(flows.filter((f) => f.format === 1).length).toBe(9);
    expect(flows.filter((f) => f.format === 2).length).toBeGreaterThan(0);
  });

  for (const flow of flows) {
    const label = `runs ${flow.format === 1 ? 'ws' : 'chat'}/${flow.name}`;
    if (!flow.serverReplay) {
      it.skip(`${label} (client-only)`, () => undefined);
    } else if (flow.name.startsWith('internal_')) {
      it.skip(`${label} (internal: needs the real host's sequencer)`, () => undefined);
    } else if (flow.featureLevel > REFERENCE_FEATURE_LEVEL) {
      it.skip(`${label} (waiting for m4-client-core-files: the reference server implements level ${REFERENCE_FEATURE_LEVEL.toString()})`, () =>
        undefined);
    } else {
      it(label, async () => {
        const result = await runFlow(flow, referenceFlowTarget());
        expect(result.steps).toBe(flow.steps.length);
      });
    }
  }
});
