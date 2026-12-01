// The engine's life against every way a session ends, and what is on disk afterwards (T13,
// K11 (d), P18 (b)); the single active tab under a takeover, a crash and a race.
import { waitFor } from '@testing-library/react';
import { DRAFTS_KEY, failureLogOf } from '@yanki/hooks';
import { describe, expect, test } from 'vitest';
import { databaseName } from '../../src/data/localData.ts';
import { SignInStepError } from '../../src/platform/session.ts';
import { ALICE, BOB, session, signIn, tab, world } from './fakes.ts';

const aliceDb = databaseName(ALICE);
const bobDb = databaseName(BOB);

describe('local data and the session', () => {
  test("another user's data goes before the engine starts; the same user's stays", async () => {
    const w = world();
    w.dbs.existing.add(aliceDb).add(bobDb);
    const t = tab(w, 'A');
    await signIn(t, ALICE);
    expect(t.layer.state.getState().phase).toBe('active');
    expect([...w.dbs.existing]).toEqual([aliceDb]);
    // Bob's database was gone before Alice's store opened.
    expect(w.dbs.log).toEqual(['A:open']);
  });

  test('sign-out: a queue warning that is cancelled keeps everything; confirmed, the engine stops and the data goes', async () => {
    const w = world();
    const t = tab(w, 'A');
    await signIn(t, ALICE);
    const client = t.clients[0];
    if (client === undefined) throw new Error('no client');
    client.pending = true;
    t.confirm = false;
    expect(await t.layer.confirmStep()).toBe('cancel');
    expect(t.layer.state.getState().phase).toBe('active');
    expect(w.dbs.existing.has(aliceDb)).toBe(true);

    t.confirm = true;
    expect(await t.layer.confirmStep()).toBe('continue');
    expect(await t.layer.teardownStep()).toBe('continue');
    expect(client.stopped).toBe(true);
    expect(w.dbs.log).toEqual(['A:open', 'A:close']);
    expect(w.dbs.existing.size).toBe(0);
    expect(t.layer.state.getState().phase).toBe('idle');
  });

  test('revoked while connected: deleted at once and the app leaves; expired: kept for the next sign-in', async () => {
    const w = world();
    const revoked = tab(w, 'A');
    await signIn(revoked, ALICE);
    revoked.clients[0]?.emit('sessionEnded', 'revoked');
    await waitFor(() => {
      expect(revoked.ended).toEqual(['revoked']);
    });
    expect(revoked.endOptions).toEqual([{}]);
    expect(revoked.clients[0]?.stopped).toBe(true);
    expect(w.dbs.existing.size).toBe(0);

    const expired = tab(w, 'B');
    await signIn(expired, ALICE);
    // A closed socket alone is not an ended session: nothing asks the server (the engine does,
    // and says so through `sessionEnded`).
    expired.clients[0]?.setWsState('closed');
    await new Promise((resolve) => setTimeout(resolve, 10));
    expect(expired.ended).toEqual([]);
    expect(expired.checks).toBe(0);
    expired.clients[0]?.emit('sessionEnded', 'expired');
    await waitFor(() => {
      expect(expired.ended).toEqual(['expired']);
    });
    expect(expired.clients[0]?.stopped).toBe(true);
    expect([...w.dbs.existing]).toEqual([aliceDb]);
  });

  test('revoked while connected and the deletion blocked: owed, and the app leaves saying so', async () => {
    const w = world();
    const t = tab(w, 'A');
    await signIn(t, ALICE);
    w.dbs.blockDelete = aliceDb;
    t.clients[0]?.emit('sessionEnded', 'revoked');
    await waitFor(() => {
      expect(t.endOptions).toEqual([{ cleanupIncomplete: true }]);
    });
    expect(t.ended).toEqual(['revoked']);
    expect(w.store.get('yanki.data.owedDeletions')).toContain(aliceDb);
    w.dbs.unblock();
  });

  test('page load without a session: by the check the app made, revoked deletes and no reason keeps', async () => {
    const w = world();
    w.dbs.existing.add(aliceDb);
    const kept = tab(w, 'A');
    kept.layer.onSessionState({ status: 'signed-out', check: { status: 'none' } });
    await new Promise((resolve) => setTimeout(resolve, 10));
    expect([...w.dbs.existing]).toEqual([aliceDb]);
    expect(kept.marked).toBe(0);

    const cleared = tab(w, 'B');
    cleared.layer.onSessionState({
      status: 'signed-out',
      check: { status: 'none', reason: 'revoked' },
    });
    await waitFor(() => {
      expect(w.dbs.existing.size).toBe(0);
    });
    expect(cleared.marked).toBe(0);
    // The app's own check answered: the layer asks the session endpoint nothing.
    expect(kept.checks + cleared.checks).toBe(0);
  });

  test('page load: a deletion that fails, or one still owed, is said on the sign-in page', async () => {
    const w = world();
    w.dbs.existing.add(aliceDb);
    w.dbs.blockDelete = aliceDb;
    const failed = tab(w, 'A');
    failed.layer.onSessionState({
      status: 'signed-out',
      check: { status: 'none', reason: 'revoked' },
    });
    await waitFor(() => {
      expect(failed.marked).toBe(1);
    });

    // The next page load, no reason given, the data still here: the debt is said again.
    const next = tab(w, 'B');
    next.layer.onSessionState({ status: 'signed-out', check: { status: 'none' } });
    await waitFor(() => {
      expect(next.marked).toBe(1);
    });

    // A sign-in endpoint answered but the check after it found no session: the refreshed state
    // lost the sentence, the debt is still owed, so it is said again.
    next.layer.onSessionState({ status: 'signed-out', check: { status: 'none' } });
    await waitFor(() => {
      expect(next.marked).toBe(2);
    });

    // The other connection closes: the queued deletion completes after all. A later load says
    // nothing, and the name is no longer owed.
    w.dbs.unblock();
    const later = tab(w, 'C');
    later.layer.onSessionState({ status: 'signed-out', check: { status: 'none' } });
    await new Promise((resolve) => setTimeout(resolve, 10));
    expect(later.marked).toBe(0);
    expect(JSON.parse(w.store.get('yanki.data.owedDeletions') ?? '[]')).toEqual([]);
  });

  test('page load with a revoked session and an immediate sign-in: the deletion finishes before the store opens', async () => {
    const w = world();
    w.dbs.existing.add(aliceDb);
    const t = tab(w, 'A');
    t.layer.onSessionState({
      status: 'signed-out',
      check: { status: 'none', reason: 'revoked' },
    });
    // A silent sign-in by the same user, while the load's session check is still under way.
    await signIn(t, ALICE);
    await new Promise((resolve) => setTimeout(resolve, 10));
    expect(t.layer.state.getState().phase).toBe('active');
    // The store the engine runs on was not deleted under it.
    expect(w.dbs.existing.has(aliceDb)).toBe(true);
    expect(w.dbs.open.get(aliceDb)).toBe(1);
  });

  test('a deletion a frozen tab blocks is owed: sign-out says so, the next sign-in pays it or fails visibly', async () => {
    const w = world();
    const t = tab(w, 'A');
    await signIn(t, ALICE);
    w.dbs.blockDelete = aliceDb;
    await expect(t.layer.teardownStep()).rejects.toThrow();
    t.layer.onSessionState({ status: 'signed-out' });
    // The browser hands the released lock on asynchronously.
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(w.store.get('yanki.data.owedDeletions')).toContain(aliceDb);

    // The same user signs in again: the owed deletion runs first and is still blocked.
    const next = tab(w, 'B');
    const error: unknown = await signIn(next, ALICE).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(SignInStepError);
    expect((error as SignInStepError).text('en')).toContain('another tab');
    expect(next.clients).toHaveLength(0);

    // The other tab is closed: the retry deletes, then starts on an empty store.
    w.dbs.unblock();
    await new Promise((resolve) => setTimeout(resolve, 0));
    await signIn(next, ALICE);
    expect(next.layer.state.getState().phase).toBe('active');
    expect(JSON.parse(w.store.get('yanki.data.owedDeletions') ?? '[]')).toEqual([]);
  });

  test('a failed sign-in step leaves the data as it was and says why', async () => {
    const w = world();
    w.dbs.existing.add(aliceDb);
    const t = tab(w, 'A', { startFails: true });
    const error: unknown = await signIn(t, ALICE).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(SignInStepError);
    expect([...w.dbs.existing]).toEqual([aliceDb]);
    expect(t.layer.state.getState().phase).toBe('idle');
  });
});

test('a draft typed just before the page is hidden or left is written then, not after the pause', async () => {
  const w = world();
  const t = tab(w, 'A');
  await signIn(t, ALICE);
  t.layer.state.getState().drafts?.set('c1', 'half a sentence');
  t.hidePage();
  // Well inside the 400 ms pause the store would otherwise wait for.
  await new Promise((resolve) => setTimeout(resolve, 20));
  expect(await t.storages[0]?.kv.get(DRAFTS_KEY)).toContain('half a sentence');
});

test('a change refused right after the engine starts is kept before any screen renders', async () => {
  const w = world();
  const t = tab(w, 'A');
  await signIn(t, ALICE);
  const fake = t.clients[0];
  if (fake === undefined) throw new Error('no client');
  // An edit queued in an earlier session, refused as soon as the connection is up.
  fake.emit('operationFailed', {
    kind: 'edit',
    conversationId: 'c1',
    messageId: 'm1',
    code: 'ERROR_CODE_FORBIDDEN',
  });
  expect(failureLogOf(fake.client).notesOf('c1')).toMatchObject([
    { kind: 'edit', messageId: 'm1' },
  ]);
});

test("a draft typed just before a reload comes back from the tab's copy, not once the data was deleted", async () => {
  const w = world();
  const sessionCopy = { value: undefined as string | undefined };
  const a = tab(w, 'A', { sessionCopy });
  await signIn(a, ALICE);
  a.layer.state.getState().drafts?.set('c1', 'typed just now');
  a.hidePage(true);
  // The store's write did not finish before the page went.
  await new Promise((resolve) => setTimeout(resolve, 20));
  await a.storages[0]?.kv.delete(DRAFTS_KEY);
  w.locks.crash();
  const reloaded = tab(w, 'A2', { sessionCopy });
  await signIn(reloaded, ALICE);
  expect(reloaded.layer.state.getState().drafts?.get('c1')).toBe('typed just now');

  // Left again, and signed out in another tab meanwhile (the database deleted): the copy the
  // tab still holds is bound to that store and comes back nowhere.
  reloaded.hidePage(true);
  expect(sessionCopy.value).toContain('typed just now');
  w.locks.crash();
  await w.dbs.destroy(databaseName(ALICE), () => undefined);
  const again = tab(w, 'A3', { sessionCopy });
  await signIn(again, ALICE);
  expect(again.layer.state.getState().drafts?.get('c1')).toBe('');
});

describe('one active tab', () => {
  test('"use here" opens the store only after the active tab closed it; the old tab shows the screen', async () => {
    const w = world();
    const a = tab(w, 'A');
    const b = tab(w, 'B');
    await signIn(a, ALICE);
    await signIn(b, ALICE);
    expect(b.layer.state.getState().phase).toBe('other-tab');
    expect(b.clients).toHaveLength(0);

    b.layer.takeOver();
    await waitFor(() => {
      expect(b.layer.state.getState().phase).toBe('active');
    });
    expect(w.dbs.log).toEqual(['A:open', 'A:close', 'B:open']);
    expect(a.layer.state.getState().phase).toBe('other-tab');
    expect(a.clients[0]?.stopped).toBe(true);
    expect(w.dbs.maxOpen).toBe(1);
  });

  test('"use here" after another user signed in elsewhere starts nothing and leaves', async () => {
    const w = world();
    const a = tab(w, 'A');
    const b = tab(w, 'B');
    await signIn(a, ALICE);
    await signIn(b, ALICE);
    // In tab A, Alice signs out and Bob signs in (the cookie is shared with B).
    await a.layer.teardownStep();
    a.layer.onSessionState({ status: 'signed-out' });
    await new Promise((resolve) => setTimeout(resolve, 0));
    await signIn(a, BOB);
    b.check = { status: 'active', session: session(BOB) };

    b.layer.takeOver();
    await waitFor(() => {
      expect(b.ended).toEqual(['expired']);
    });
    expect(b.clients).toHaveLength(0);
    expect(b.layer.state.getState().phase).toBe('idle');
    // Bob's database (and its queue) is untouched; Alice's name was never kept for it.
    expect(w.dbs.existing.has(bobDb)).toBe(true);
  });

  test('a sign-out keeps the lock until the app is signed out: a waiting tab never opens the store being deleted', async () => {
    const w = world();
    const a = tab(w, 'A');
    const b = tab(w, 'B');
    await signIn(a, ALICE);
    await signIn(b, ALICE);
    // B waits after "use here" (A does not hear it), then A signs out.
    a.freeze();
    b.layer.takeOver();
    expect(await a.layer.teardownStep()).toBe('continue');
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(b.layer.state.getState().phase).toBe('taking-over');
    expect(b.clients).toHaveLength(0);

    // The server ended the session, then the app is signed out: B gets the lock and leaves.
    b.check = { status: 'none' };
    a.layer.onSessionState({ status: 'signed-out' });
    await waitFor(() => {
      expect(b.ended).toEqual(['expired']);
    });
    expect(b.clients).toHaveLength(0);
    expect(w.dbs.existing.size).toBe(0);
  });

  test('a frozen active tab: the screen says to close it; once the tab is gone, the waiting tab takes over', async () => {
    const w = world();
    const a = tab(w, 'A');
    const b = tab(w, 'B');
    await signIn(a, ALICE);
    await signIn(b, ALICE);
    a.freeze();
    b.layer.takeOver();
    await waitFor(() => {
      expect(b.layer.state.getState().takeoverWaiting).toBe(true);
    });
    // Never stolen: B waits while A holds the lock.
    expect(b.layer.state.getState().phase).toBe('taking-over');
    expect(b.clients).toHaveLength(0);
    // The user closes A (or it crashes): the browser releases its lock.
    w.locks.crash();
    await waitFor(() => {
      expect(b.layer.state.getState().phase).toBe('active');
    });
    expect(b.layer.state.getState().takeoverWaiting).toBe(false);
  });

  test('two tabs press "use here" at once: one after the other, never two engines', async () => {
    const w = world();
    const a = tab(w, 'A');
    const b = tab(w, 'B');
    const c = tab(w, 'C');
    await signIn(a, ALICE);
    await signIn(b, ALICE);
    await signIn(c, ALICE);
    b.layer.takeOver();
    c.layer.takeOver();
    await waitFor(() => {
      const phases = [a, b, c].map((x) => x.layer.state.getState().phase);
      expect(phases.filter((phase) => phase === 'active')).toHaveLength(1);
      expect(phases.filter((phase) => phase === 'other-tab')).toHaveLength(2);
    });
    expect(w.dbs.maxOpen).toBe(1);
  });
});
