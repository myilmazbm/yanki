import { describe, expect, it } from 'vitest';
import { findFixturesRoot, loadFlowFixtures, referenceFlowTarget, runFlow } from '../src/index.js';

/**
 * Every golden flow — the nine v1 files of `api/fixtures/ws`, normalised, and the M2 files of
 * `api/fixtures/chat` — parses with the v2 parser and runs once against the reference server
 * (docs/protocol.md "Koşucular"). A fixture that the reference server cannot execute is either
 * wrong or describes behaviour the protocol text does not define.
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
    it(`runs ${flow.format === 1 ? 'ws' : 'chat'}/${flow.name}`, async () => {
      const result = await runFlow(flow, referenceFlowTarget());
      expect(result.steps).toBe(flow.steps.length);
    });
  }
});
