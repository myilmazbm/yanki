import fc from 'fast-check';
import { describe, it } from 'vitest';
import { command, replayParameters, runConvergence } from './convergence.js';

describe('client convergence (property)', () => {
  it('converges to the server under the M2 and M3 disorder, rollbacks, drops and crashes', async () => {
    await fc.assert(
      fc.asyncProperty(
        fc.integer(),
        fc.array(command, { minLength: 20, maxLength: 80 }),
        (seed, commands) => runConvergence(seed, commands),
      ),
      { numRuns: Number(process.env.YANKI_PROPERTY_RUNS ?? 100), ...replayParameters() },
    );
  });
});
