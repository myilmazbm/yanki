import { describe, expect, it } from 'vitest';
import type { ChatHarness } from './chat-harness.js';
import { createChatHarness } from './chat-harness.js';

/** The outbox entries of a conversation the person is no longer in (docs/client-core.md "İşlem kuyruğu"). */

interface Setup {
  h: ChatHarness;
  owner: string;
  /** Holds one failed send; the group the person leaves. */
  group: string;
  /** Holds one failed send too; the person stays in it. */
  stays: string;
}

/** Two groups with a failed send each. */
async function setup(): Promise<Setup> {
  const h = createChatHarness();
  const owner = h.server.addUser('owner');
  const group = h.server.createGroup(owner, [h.userId]);
  const stays = h.server.createGroup(owner, [h.userId]);
  const failed = [group, stays].map((conversationId, i) => ({
    clientMsgId: `0190f5b4-0000-7000-8000-00000000000${i.toString()}`,
    conversationId,
    body: 'refused',
    metadata: '',
    createdAt: 0,
    order: i + 1,
    state: 'failed' as const,
    transmitted: true,
    error: 'ERROR_CODE_FORBIDDEN',
  }));
  await h.storage.write({ putOutbox: failed });
  await h.start();
  await h.advance(5_000);
  expect(h.client.outbox.list().map((e) => e.state)).toEqual(['failed', 'failed']);
  return { h, owner, group, stays };
}

/** Lets the frames of the last server action in, then gives the engine `ms`. */
async function after(h: ChatHarness, ms: number): Promise<void> {
  await h.settle();
  await h.advance(ms);
}

const bodies = (h: ChatHarness): string[] => h.client.outbox.list().map((e) => e.body);

async function failedInAudit(h: ChatHarness): Promise<number> {
  const run = h.client.runLossAudit();
  await after(h, 5_000);
  return (await run).failedOperations;
}

describe('a conversation the person left or was removed from', () => {
  it.each(['while connected', 'while away'])(
    'takes its failed and waiting sends with it, and no other: removed %s',
    async (when) => {
      const { h, owner, group, stays } = await setup();
      expect(await failedInAudit(h)).toBe(2);
      if (when === 'while away') {
        h.server.dropClients();
        await h.settle();
      } else {
        // Written at the moment of the removal, and refused.
        h.server.removeMember(owner, group, h.userId);
      }
      const waiting = await h.client.send(group, 'waiting');
      await h.client.addReaction(group, { clientMsgId: waiting }, '👍');
      if (when === 'while away') h.server.removeMember(owner, group, h.userId);
      await after(h, 20_000);

      expect(h.client.engine.conversation(group)).toBeUndefined();
      expect((await h.storage.listOutbox()).map((e) => e.conversationId)).toEqual([stays]);
      expect(h.client.outbox.list().map((e) => e.conversationId)).toEqual([stays]);
      expect(h.client.outbox.operations()).toEqual([]);
      // The real failed send still counts.
      expect(await failedInAudit(h)).toBe(1);
      h.dispose();
    },
  );

  it('clears what an earlier version left behind', async () => {
    const { h, owner, group, stays } = await setup();
    const left = (await h.storage.listOutbox()).filter((e) => e.conversationId === group);
    h.server.removeMember(owner, group, h.userId);
    await after(h, 5_000);
    await h.storage.write({ putOutbox: left });
    await h.crash();
    await h.settle();
    await h.advance(5_000);
    expect((await h.storage.listOutbox()).map((e) => e.conversationId)).toEqual([stays]);
    h.dispose();
  });

  it('keeps them when the person is added back before the next /sync', async () => {
    const { h, owner, group } = await setup();
    // Both frames in one write, then one frame a write.
    for (const settle of [false, true]) {
      h.server.removeMember(owner, group, h.userId);
      if (settle) {
        await h.settle();
        expect(h.client.engine.conversation(group)).toBeUndefined();
      }
      h.server.addMembers(owner, group, [h.userId]);
      await after(h, 5_000);
      expect(h.client.engine.conversation(group)?.synced).toBe(true);
      expect(bodies(h)).toEqual(['refused', 'refused']);
    }
    h.dispose();
  });

  it('keeps them when the person is added back while the /sync that misses the group is out', async () => {
    const { h, owner, group } = await setup();
    const sync = h.client.api.sync.bind(h.client.api);
    let release: () => void = () => undefined;
    let calls = 0;
    h.client.api.sync = async () => {
      const result = await sync();
      calls += 1;
      if (calls === 1) await new Promise<void>((resolve) => (release = resolve));
      return result;
    };
    h.server.removeMember(owner, group, h.userId);
    await after(h, 3_000);
    expect(calls).toBe(1);
    h.server.addMembers(owner, group, [h.userId]);
    await h.settle();
    release();
    await after(h, 5_000);
    expect(calls).toBeGreaterThan(1);
    expect(h.client.engine.conversation(group)?.synced).toBe(true);
    expect(bodies(h)).toEqual(['refused', 'refused']);
    h.dispose();
  });

  it('is told apart from a conversation reset by another lineage: that keeps its sends', async () => {
    const { h } = await setup();
    h.server.reference.lineage = 'after-restore';
    const reset = h.client.reconcile();
    await after(h, 5_000);
    await reset;
    expect(bodies(h)).toEqual(['refused', 'refused']);
    h.dispose();
  });
});
