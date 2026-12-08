// A tab of an older version and the single active tab (T13, the lead's decision of 2026-12-06): it
// learns it is out of date before it takes the app from a working tab, and says so.
import { waitFor } from '@testing-library/react';
import { STORAGE_SCHEMA_VERSION } from '@yanki/core';
import { describe, expect, test } from 'vitest';
import { IdbStorage } from '@yanki/storage-idb';
import { newerOnDisk } from '../../src/data/activeTab.ts';
import { databaseName } from '../../src/data/localData.ts';
import { ALICE, BOB, signIn, tab, world } from './fakes.ts';

const NOW = STORAGE_SCHEMA_VERSION;

function releaseRequests(posted: readonly unknown[]): unknown[] {
  return posted.filter((m) => (m as { type?: unknown }).type === 'yanki.release');
}

describe('an out-of-date tab', () => {
  test('a holder asked by a tab of a newer schema hands over as usual, then is out of date', async () => {
    const w = world();
    const a = tab(w, 'A');
    const next = tab(w, 'N', { schema: NOW + 1 });
    await signIn(a, ALICE);
    await signIn(next, ALICE);
    next.layer.takeOver();
    await waitFor(() => {
      expect(next.layer.state.getState().phase).toBe('active');
    });
    expect(releaseRequests(w.bus.posted)[0]).toMatchObject({ schema: NOW + 1 });
    expect(w.dbs.log).toEqual(['A:open', 'A:close', 'N:open']);
    expect(a.clients[0]?.stopped).toBe(true);
    expect(a.layer.state.getState()).toMatchObject({ phase: 'other-tab', outdated: true });
    // No "use here" from an out-of-date tab.
    a.layer.takeOver();
    expect(a.layer.state.getState().phase).toBe('other-tab');
  });

  test('a request with the same schema, or with none (an M3 tab), is answered as before', async () => {
    const w = world();
    const a = tab(w, 'A');
    const b = tab(w, 'B');
    const m3 = tab(w, 'M3', { schema: null });
    await signIn(a, ALICE);
    await signIn(b, ALICE);
    await signIn(m3, ALICE);
    b.layer.takeOver();
    await waitFor(() => {
      expect(b.layer.state.getState().phase).toBe('active');
    });
    expect(a.layer.state.getState()).toMatchObject({ phase: 'other-tab', outdated: false });
    m3.layer.takeOver();
    await waitFor(() => {
      expect(m3.layer.state.getState().phase).toBe('active');
    });
    expect(releaseRequests(w.bus.posted).at(-1)).not.toHaveProperty('schema');
    expect(b.layer.state.getState()).toMatchObject({ phase: 'other-tab', outdated: false });
  });

  test('"use here" against a newer store asks nothing of the working tab and is out of date', async () => {
    const w = world();
    const a = tab(w, 'A');
    const b = tab(w, 'B', { storeIsNewer: () => Promise.resolve(true) });
    await signIn(a, ALICE);
    await signIn(b, ALICE);
    b.layer.takeOver();
    await waitFor(() => {
      expect(b.layer.state.getState()).toMatchObject({ phase: 'other-tab', outdated: true });
    });
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(releaseRequests(w.bus.posted)).toEqual([]);
    expect(a.layer.state.getState()).toMatchObject({ phase: 'active', outdated: false });
    expect(a.clients[0]?.stopped).toBe(false);
    expect(b.clients).toHaveLength(0);
  });

  test('a store that becomes newer while "use here" waits ends the wait: no later request is sent', async () => {
    const w = world();
    const a = tab(w, 'A');
    let upgraded = false;
    const b = tab(w, 'B', { storeIsNewer: () => Promise.resolve(upgraded) });
    await signIn(a, ALICE);
    await signIn(b, ALICE);
    a.freeze(); // A neither answers nor lets go: B keeps repeating its request.
    b.layer.takeOver();
    await waitFor(() => {
      expect(releaseRequests(w.bus.posted).length).toBeGreaterThanOrEqual(2);
    });
    upgraded = true;
    await waitFor(() => {
      expect(b.layer.state.getState()).toMatchObject({ phase: 'other-tab', outdated: true });
    });
    const asked = releaseRequests(w.bus.posted).length;
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(releaseRequests(w.bus.posted)).toHaveLength(asked);
    expect(a.layer.state.getState()).toMatchObject({ phase: 'active', outdated: false });
    expect(b.clients).toHaveLength(0);
  });

  test('a holder does not hand over to a lower-schema request sent before its upgrade, starting or started', async () => {
    const w = world();
    let started: () => void = () => undefined;
    const upgrade = new Promise<void>((resolve) => {
      started = resolve;
    });
    const next = tab(w, 'N', { schema: NOW + 1, startWaits: upgrade });
    let upgraded = false;
    const old = tab(w, 'O', { storeIsNewer: () => Promise.resolve(upgraded) });
    const nextIn = signIn(next, ALICE);
    await waitFor(() => {
      expect(next.layer.state.getState().phase).toBe('starting');
    });
    await signIn(old, ALICE);
    // O's requests are looked at before the upgrade (the store still at today's schema); the test
    // decides when each reaches N.
    w.bus.hold();
    old.layer.takeOver();
    await waitFor(() => {
      expect(releaseRequests(w.bus.posted)).not.toEqual([]);
    });
    // The first reaches N while N starts: N keeps nothing of it for after its start.
    w.bus.deliver();
    expect(next.layer.state.getState().phase).toBe('starting');
    // The next is sent, still before the upgrade, and is on its way while N's start ends.
    w.bus.hold();
    const sent = releaseRequests(w.bus.posted).length;
    await waitFor(() => {
      expect(releaseRequests(w.bus.posted).length).toBeGreaterThan(sent);
    });
    upgraded = true;
    started();
    await nextIn;
    expect(next.layer.state.getState()).toMatchObject({ phase: 'active', outdated: false });
    // It arrives at the started N, whose store O's code cannot open: N does not hand over.
    w.bus.deliver();
    expect(next.layer.state.getState()).toMatchObject({ phase: 'active', outdated: false });
    // O's next look at the disk finds the store newer: out of date, nothing taken.
    await waitFor(() => {
      expect(old.layer.state.getState()).toMatchObject({ phase: 'other-tab', outdated: true });
    });
    expect(next.layer.state.getState()).toMatchObject({ phase: 'active', outdated: false });
    expect(next.clients[0]?.stopped).toBe(false);
    expect(w.dbs.log).toEqual(['N:open']);
  });

  test('where the disk cannot be read first, the request goes; a store found newer at the open is out of date', async () => {
    const w = world();
    const a = tab(w, 'A');
    const b = tab(w, 'B', { storeIsNewer: () => Promise.resolve(undefined), startFails: 'newer' });
    await signIn(a, ALICE);
    await signIn(b, ALICE);
    b.layer.takeOver();
    await waitFor(() => {
      expect(b.layer.state.getState()).toMatchObject({
        phase: 'other-tab',
        outdated: true,
        takeoverFailed: false,
      });
    });
    expect(releaseRequests(w.bus.posted)).not.toEqual([]);
    // The lock went with the failed start: the working tab takes the app back with "use here".
    expect(a.layer.state.getState().phase).toBe('other-tab');
    a.layer.takeOver();
    await waitFor(() => {
      expect(a.layer.state.getState().phase).toBe('active');
    });
  });

  test('a failed open for any other reason still says it could not open in this tab', async () => {
    const w = world();
    const a = tab(w, 'A');
    const b = tab(w, 'B', { startFails: true });
    await signIn(a, ALICE);
    await signIn(b, ALICE);
    b.layer.takeOver();
    await waitFor(() => {
      expect(b.layer.state.getState()).toMatchObject({
        phase: 'other-tab',
        outdated: false,
        takeoverFailed: true,
      });
    });
  });
});

test("the store on disk: newer only above this code's schema, and only this name", async () => {
  const name = databaseName(ALICE);
  const disk = (version: number) => ({
    databases: () =>
      Promise.resolve([
        { name, version },
        { name: databaseName(BOB), version: (NOW + 1) * 10 },
      ]),
  });
  expect(await newerOnDisk(disk(NOW * 10), name, NOW)).toBe(false);
  expect(await newerOnDisk(disk((NOW + 1) * 10), name, NOW)).toBe(true);
  expect(await newerOnDisk(disk(NOW * 10), databaseName('nobody'), NOW)).toBe(false);
  expect(await newerOnDisk({}, name, NOW)).toBeUndefined();
  expect(
    await newerOnDisk({ databases: () => Promise.reject(new Error('denied')) }, name, NOW),
  ).toBeUndefined();
});

test("the app's reading of the disk agrees with the adapter's refusal at the open", async () => {
  // The adapter keeps the native version per schema in its own code; this pins the app's copy to it.
  const name = databaseName(ALICE);
  for (const version of [NOW * 10, NOW * 10 + 1, (NOW + 1) * 10]) {
    const factory = {
      databases: () => Promise.resolve([{ name, version }]),
      open: () => {
        throw new Error('no engine in this test');
      },
    } as unknown as IDBFactory;
    const refused = await new IdbStorage({
      name,
      indexedDB: factory,
      IDBKeyRange: Object as never,
    })
      .open()
      .then(
        () => false,
        (error: unknown) => error instanceof Error && error.name === 'StorageNewerError',
      );
    expect({ version, newer: await newerOnDisk(factory, name, NOW) }).toEqual({
      version,
      newer: refused,
    });
  }
});
