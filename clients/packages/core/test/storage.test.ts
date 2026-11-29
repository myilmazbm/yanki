import { describe, it } from 'vitest';
import { MemoryStorage } from '../src/index.js';
import { runStorageConformance } from '../src/storage/conformance.js';

// The reference adapter runs the same suite every other adapter runs.
runStorageConformance({ describe, it }, 'MemoryStorage', {
  create: () => Promise.resolve(new MemoryStorage()),
  // A MemoryStorage instance is the "database": a restarted client gets the same instance.
  reopen: (storage) => Promise.resolve(storage),
});
