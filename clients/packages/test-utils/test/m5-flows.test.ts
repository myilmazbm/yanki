import { readdirSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';
import { parseFlowFixture, referenceFlowTarget, runFlow } from '../src/index.js';

/**
 * The level-5 flows of the calls a client shows ("M5 ekleri", the flow table: a ring that stops on
 * the other device, a reconnect that gets the ring back, the deadline), in the final format. They
 * stay here, outside `api/fixtures`, while the server's bodies answer 501: the server runner would
 * run them there. m5-integration moves them once both sides pass.
 */
const folder = join(dirname(fileURLToPath(import.meta.url)), 'm5-flows');

describe('M5 flows against the reference server', () => {
  const files = readdirSync(folder).filter((name) => name.endsWith('.json'));
  it('finds the flows', () => {
    expect(files.sort()).toEqual([
      'm5_call_reconnect_ringing.json',
      'm5_call_ring_accept.json',
      'm5_call_ring_timeout.json',
    ]);
  });
  for (const file of files) {
    it(`runs ${file}`, async () => {
      const flow = parseFlowFixture(join(folder, file));
      expect(flow.featureLevel).toBe(5);
      const result = await runFlow(flow, referenceFlowTarget());
      expect(result.steps).toBe(flow.steps.length);
    });
  }
});
