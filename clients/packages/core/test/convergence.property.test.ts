import fc from 'fast-check';
import { describe, it } from 'vitest';
import { command, runConvergence } from './convergence.js';

describe('client convergence (property)', () => {
  it('converges to the server under loss, duplication, reordering, drops and crashes', async () => {
    await fc.assert(
      fc.asyncProperty(
        fc.integer(),
        fc.array(command, { minLength: 5, maxLength: 60 }),
        (seed, commands) => runConvergence(seed, commands),
      ),
      { numRuns: Number(process.env.YANKI_PROPERTY_RUNS ?? 100) },
    );
  });
});
