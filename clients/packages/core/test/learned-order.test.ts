import { expect, it } from 'vitest';
import { MemoryStorage } from '../src/index.js';
import type { Storage } from '../src/index.js';
import { createChatHarness } from './chat-harness.js';

// P20 (gy) 4: a conversation without messages that the device learns of after its first `/sync`
// sorts by the time it learned of it, not below every conversation with a message; ones that were
// there at the first sync keep their place; the time survives a restart and goes with a cleared
// store.
it('a conversation new to the device sorts by when it was learned until its first message', async () => {
  let storage: Storage = new MemoryStorage();
  const h = createChatHarness({ openStorage: () => storage });
  try {
    const bob = h.server.addUser('bob');
    const quiet = h.server.createGroup(bob, [h.userId], 'eski ve boş');
    const busy = h.server.createGroup(bob, [h.userId], 'mesajlı');
    h.server.actor(bob).send(busy, 'merhaba');
    await h.start();
    await h.advance(1_000);
    const order = (): string[] => h.client.store.getState().conversations.map((view) => view.id);
    const learnedAt = (id: string): number | undefined =>
      h.client.store.conversation(id)?.learnedAt;
    expect(order()).toEqual([busy, quiet]);
    expect(learnedAt(quiet)).toBeUndefined();

    // Bob adds the user to two new groups, later than the busy group's message.
    await h.advance(5_000);
    const added = h.server.createGroup(bob, [h.userId], 'yeni');
    await h.advance(30_000);
    const second = h.server.createGroup(bob, [h.userId], 'daha yeni');
    await h.advance(30_000);
    expect(order()).toEqual([second, added, busy, quiet]);
    const at = learnedAt(added);
    expect(at).toBeDefined();
    expect(learnedAt(second) ?? 0).toBeGreaterThan(at ?? Infinity);

    // A restart on the same store keeps the times.
    await h.crash();
    await h.advance(1_000);
    expect(order()).toEqual([second, added, busy, quiet]);
    expect(learnedAt(added)).toBe(at);

    // The first message takes over: the time is no longer used.
    h.server.actor(bob).send(second, 'ilk mesaj');
    await h.advance(1_000);
    expect(learnedAt(second)).toBeUndefined();
    expect(h.client.store.conversation(second)?.lastMessageAt).toBeDefined();

    // A cleared store syncs again: everything it gets is there at its first sync.
    storage = new MemoryStorage();
    await h.crash();
    await h.advance(1_000);
    expect(learnedAt(added)).toBeUndefined();
    expect(order().slice(-2)).toEqual([quiet, added].sort());
  } finally {
    h.dispose();
  }
});
