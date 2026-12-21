// T13 within one tab: a document that replaces the active one (F5, another address of the app) may
// find the lock still held by the document it replaces; a real second tab sees the screen at once.
import { describe, expect, test } from 'vitest';
import { TAB_RECORD_KEY, TabLock } from '../../src/data/activeTab.ts';
import type { LockManagerLike, TabStoreLike } from '../../src/data/activeTab.ts';
import { FakeBus, FakeLocks } from './fakes.ts';

const BOUND = 300;

/** One tab's session storage (its documents share it; a duplicated tab gets a copy). */
function tabStore(): TabStoreLike & { readonly items: Map<string, string> } {
  const items = new Map<string, string>();
  return {
    items,
    getItem: (key) => items.get(key) ?? null,
    setItem: (key, value) => {
      items.set(key, value);
    },
    removeItem: (key) => {
      items.delete(key);
    },
  };
}

function load(locks: LockManagerLike, bus: FakeBus, store: TabStoreLike, id: string) {
  const channel = bus.channel();
  const lock = new TabLock({
    locks,
    channel,
    tabId: id,
    tabStore: store,
    predecessorWaitMs: BOUND,
  });
  /** The document went: it answers nothing any more (its lock is the browser's to let go). */
  const gone = () => {
    channel.close();
  };
  return { lock, gone };
}

async function timed<T>(run: () => Promise<T>): Promise<[T, number]> {
  const started = Date.now();
  const value = await run();
  return [value, Date.now() - started];
}

describe('one active tab across the documents of a tab', () => {
  test('a lone tab that loads a new document becomes active without the screen, never beside its predecessor', async () => {
    const locks = new FakeLocks();
    const bus = new FakeBus();
    const store = tabStore();
    const first = load(locks, bus, store, 'doc-1');
    expect(await first.lock.tryAcquire()).toBe(true);
    // F5: the old document goes; the browser lets its lock go a moment later.
    first.gone();
    const second = load(locks, bus, store, 'doc-2');
    const asked = second.lock.tryAcquire();
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(second.lock.held).toBe(false);
    first.lock.release();
    expect(await asked).toBe(true);
    expect(store.items.get(TAB_RECORD_KEY)).toBe('doc-2');
  });

  test('a document that goes while its ask is open has already left its record', () => {
    const store = tabStore();
    const never: LockManagerLike = { request: () => new Promise(() => undefined) };
    void load(never, new FakeBus(), store, 'doc-1').lock.tryAcquire();
    expect(store.items.get(TAB_RECORD_KEY)).toBe('doc-1');
  });

  test('a real second tab sees the screen at once', async () => {
    const locks = new FakeLocks();
    const bus = new FakeBus();
    expect(await load(locks, bus, tabStore(), 'holder').lock.tryAcquire()).toBe(true);
    const store = tabStore();
    const [got, ms] = await timed(() => load(locks, bus, store, 'other').lock.tryAcquire());
    expect(got).toBe(false);
    expect(ms).toBeLessThan(BOUND / 2);
    // Refused, it keeps no record: its own F5 later is told at once too.
    expect(store.items.has(TAB_RECORD_KEY)).toBe(false);
  });

  test('a duplicate of the active tab (its record copied) is told at once; the holder keeps the app', async () => {
    const locks = new FakeLocks();
    const bus = new FakeBus();
    const original = tabStore();
    const holder = load(locks, bus, original, 'holder');
    expect(await holder.lock.tryAcquire()).toBe(true);
    const copy = tabStore();
    copy.setItem(TAB_RECORD_KEY, original.getItem(TAB_RECORD_KEY) ?? '');
    const duplicate = load(locks, bus, copy, 'duplicate');
    const [got, ms] = await timed(() => duplicate.lock.tryAcquire());
    expect(got).toBe(false);
    expect(ms).toBeLessThan(BOUND / 2);
    expect(holder.lock.held).toBe(true);
    // The wait was withdrawn: when the holder lets go, nobody gets the lock behind its back.
    holder.lock.release();
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(duplicate.lock.held).toBe(false);
  });

  test('a holder past its pagehide does not answer, and answers again once a pageshow restores it', async () => {
    const locks = new FakeLocks();
    const bus = new FakeBus();
    const store = tabStore();
    const first = load(locks, bus, store, 'doc-1');
    expect(await first.lock.tryAcquire()).toBe(true);
    // Restored from the back-forward cache: alive and answering, so a copy is told at once.
    first.lock.pageHidden();
    first.lock.pageRestored();
    const copy = tabStore();
    copy.setItem(TAB_RECORD_KEY, 'doc-1');
    const [told, ms] = await timed(() => load(locks, bus, copy, 'copy').lock.tryAcquire());
    expect(told).toBe(false);
    expect(ms).toBeLessThan(BOUND / 2);
    // Going (F5): it still runs but does not answer; its lock goes to the next document.
    first.lock.pageHidden();
    const second = load(locks, bus, store, 'doc-2');
    const asked = second.lock.tryAcquire();
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(second.lock.held).toBe(false);
    first.lock.release();
    expect(await asked).toBe(true);
  });

  test('a frozen predecessor that never lets go leaves the screen after the bound', async () => {
    const locks = new FakeLocks();
    const bus = new FakeBus();
    const store = tabStore();
    const first = load(locks, bus, store, 'doc-1');
    expect(await first.lock.tryAcquire()).toBe(true);
    first.gone();
    const [got, ms] = await timed(() => load(locks, bus, store, 'doc-2').lock.tryAcquire());
    expect(got).toBe(false);
    expect(ms).toBeGreaterThanOrEqual(BOUND - 20);
    expect(first.lock.held).toBe(true);
  });
});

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
