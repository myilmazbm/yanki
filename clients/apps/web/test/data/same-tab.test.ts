// T13 within one tab: one document never denies itself the lock.
import { expect, test } from 'vitest';
import { TabLock } from '../../src/data/activeTab.ts';
import type { LockManagerLike } from '../../src/data/activeTab.ts';
import { FakeLocks } from './fakes.ts';

test('one document that asks twice before the first answer shares that answer', async () => {
  // A browser answers a lock request later, never in the same turn.
  const fake = new FakeLocks();
  const locks: LockManagerLike = {
    request: async (name, options, callback) => {
      await new Promise((resolve) => setTimeout(resolve, 0));
      return fake.request(name, options, callback);
    },
  };
  const lock = new TabLock({ locks, channel: undefined, tabId: 'A' });
  const both = await Promise.all([lock.tryAcquire(), lock.tryAcquire()]);
  expect(both).toEqual([true, true]);
});
