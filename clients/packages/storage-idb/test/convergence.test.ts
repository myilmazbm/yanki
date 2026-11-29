import fc from 'fast-check';
import { IDBFactory, IDBKeyRange } from 'fake-indexeddb';
import { describe, it } from 'vitest';
import { command, runConvergence } from '@yanki/core/testing/convergence';
import { IdbStorage } from '../src/index.js';

// The engine's convergence property (packages/core/test/convergence.property.test.ts) on this
// adapter: every client process opens its own IdbStorage on one fake IndexedDB, as a restarted
// tab would. A real browser engine is the end-to-end package's run.
describe('client convergence on IdbStorage (property)', () => {
  it('converges to the server under loss, duplication, reordering, drops and crashes', async () => {
    await fc.assert(
      fc.asyncProperty(
        fc.integer(),
        fc.array(command, { minLength: 5, maxLength: 60 }),
        (seed, commands) => {
          const indexedDB = new IDBFactory();
          return runConvergence(seed, commands, {
            openStorage: () => new IdbStorage({ name: 'yanki-property', indexedDB, IDBKeyRange }),
          });
        },
      ),
      { numRuns: Number(process.env.YANKI_PROPERTY_RUNS ?? 100) },
    );
  }, 30_000);
});
