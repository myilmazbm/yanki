import fc from 'fast-check';
import { expect } from 'vitest';
import type { FakeChatActor } from '@yanki/test-utils';
import type { ChatHarnessOptions } from './chat-harness.js';
import { clientView, createChatHarness, divergence, watermarkViolations } from './chat-harness.js';

/**
 * Exit criterion 2 (docs/m2-plan.md §1.3), client side: under random loss, duplication and
 * reordering of the live path, dropped connections, failing HTTP calls and client crashes, the
 * client's committed state converges to the server's, and the outbox loses, duplicates or
 * reorders nothing. The property itself runs in `convergence.property.test.ts`; the IndexedDB
 * adapter runs it on its own store (`@yanki/storage-idb`).
 */

export type Command =
  | { kind: 'other-send'; conversation: number; actor: number }
  | { kind: 'other-delete'; conversation: number; actor: number; pick: number }
  | { kind: 'client-send'; conversation: number }
  | { kind: 'client-delete'; conversation: number; pick: number }
  | { kind: 'new-group'; actor: number }
  | { kind: 'membership'; conversation: number; includeHistory: boolean }
  | { kind: 'drop' }
  | { kind: 'crash' }
  | { kind: 'wait'; ms: number };

export const command: fc.Arbitrary<Command> = fc.oneof(
  {
    weight: 6,
    arbitrary: fc.record({
      kind: fc.constant('other-send' as const),
      conversation: fc.nat(3),
      actor: fc.nat(1),
    }),
  },
  {
    weight: 2,
    arbitrary: fc.record({
      kind: fc.constant('other-delete' as const),
      conversation: fc.nat(3),
      actor: fc.nat(1),
      pick: fc.nat(50),
    }),
  },
  {
    weight: 4,
    arbitrary: fc.record({ kind: fc.constant('client-send' as const), conversation: fc.nat(3) }),
  },
  {
    weight: 1,
    arbitrary: fc.record({
      kind: fc.constant('client-delete' as const),
      conversation: fc.nat(3),
      pick: fc.nat(50),
    }),
  },
  {
    weight: 1,
    arbitrary: fc.record({ kind: fc.constant('new-group' as const), actor: fc.nat(1) }),
  },
  {
    weight: 1,
    arbitrary: fc.record({
      kind: fc.constant('membership' as const),
      conversation: fc.nat(3),
      includeHistory: fc.boolean(),
    }),
  },
  { weight: 1, arbitrary: fc.constant({ kind: 'drop' as const }) },
  { weight: 1, arbitrary: fc.constant({ kind: 'crash' as const }) },
  {
    weight: 4,
    arbitrary: fc.record({
      kind: fc.constant('wait' as const),
      ms: fc.integer({ min: 0, max: 3_000 }),
    }),
  },
);

/** One run of the property: the commands under chaos, then the convergence checks. */
export async function runConvergence(
  seed: number,
  commands: readonly Command[],
  options: Pick<ChatHarnessOptions, 'openStorage'> = {},
): Promise<void> {
  const h = createChatHarness({
    ...options,
    seed,
    chaos: { loss: 0.2, duplicate: 0.2, reorder: 0.25, httpFailure: 0.15 },
  });
  try {
    const bob = h.server.addUser('bob');
    const carol = h.server.addUser('carol');
    const actors: FakeChatActor[] = [h.server.actor(bob), h.server.actor(carol)];
    const conversations = [
      h.server.createGroup(bob, [h.userId, carol], 'Ekip'),
      h.server.createGroup(carol, [h.userId, bob]),
    ];
    const owners = [bob, carol];
    const removed = new Set<string>(); // conversations the client was removed from
    const own = new Map<string, string[]>(); // conversation → sent message ids (actor)
    const sentBodies = new Map<string, string[]>(); // conversation → client bodies, send order
    let counter = 0;
    await h.start();

    for (const step of commands) {
      const conversation =
        conversations[('conversation' in step ? step.conversation : 0) % conversations.length] ??
        '';
      switch (step.kind) {
        case 'other-send': {
          const actor = actors[step.actor] ?? actors[0];
          if (actor === undefined) break;
          counter += 1;
          const { id } = actor.send(conversation, `other ${counter.toString()}`);
          const key = `${actor.userId}|${conversation}`;
          own.set(key, [...(own.get(key) ?? []), id]);
          break;
        }
        case 'other-delete': {
          const actor = actors[step.actor] ?? actors[0];
          if (actor === undefined) break;
          const ids = own.get(`${actor.userId}|${conversation}`) ?? [];
          const id = ids[step.pick % Math.max(1, ids.length)];
          if (id !== undefined) actor.delete(conversation, id);
          break;
        }
        case 'client-send': {
          if (removed.has(conversation)) break;
          counter += 1;
          const body = `client ${counter.toString()}`;
          await h.client.send(conversation, body);
          sentBodies.set(conversation, [...(sentBodies.get(conversation) ?? []), body]);
          break;
        }
        case 'client-delete': {
          const mine = (await h.client.listMessages(conversation, { limit: 1_000 })).filter(
            (m) => m.senderId === h.userId,
          );
          const target = mine[step.pick % Math.max(1, mine.length)];
          if (target !== undefined && h.client.ws.state === 'open') {
            await h.client.deleteMessage(conversation, target.id).catch(() => undefined);
          }
          break;
        }
        case 'new-group': {
          const owner = actors[step.actor]?.userId ?? bob;
          conversations.push(h.server.createGroup(owner, [h.userId, bob, carol]));
          owners.push(owner);
          break;
        }
        case 'membership': {
          // The owner removes the client, or adds it back (K7: with or without the history).
          const index = step.conversation % conversations.length;
          const owner = owners[index] ?? bob;
          if (removed.delete(conversation)) {
            h.server.addMembers(owner, conversation, [h.userId], step.includeHistory);
          } else {
            h.server.removeMember(owner, conversation, h.userId);
            removed.add(conversation);
          }
          break;
        }
        case 'drop':
          h.server.dropClients();
          break;
        case 'crash':
          await h.crash();
          break;
        case 'wait':
          await h.advance(step.ms);
          break;
      }
      await h.settle(2);
      // The watermarks never claim what is not applied, at any instant.
      expect(watermarkViolations(h.server.truth(h.userId), await clientView(h.storage))).toEqual(
        [],
      );
    }

    // Quiet for 30 s (well before the periodic reconciliation): every hole the client could
    // see is filled over HTTP by then (rule 4).
    h.server.chaos = {};
    h.server.releaseHeld();
    await h.advance(30_000);
    for (const c of (await clientView(h.storage)).conversations.values()) {
      if (c.synced)
        expect({ id: c.id, seq: c.seqApplied, rev: c.revApplied }).toEqual({
          id: c.id,
          seq: [],
          rev: [],
        });
    }

    await h.quiesce();
    const truth = h.server.truth(h.userId);
    expect(divergence(truth, await clientView(h.storage))).toEqual([]);
    // A send is refused only because the client was removed from the conversation meanwhile.
    const failed = (await h.storage.listOutbox()).filter((entry) => entry.state === 'failed');
    for (const entry of failed) expect(entry.error).toBe('ERROR_CODE_NOT_FOUND');
    const refused = new Set(failed.map((entry) => entry.body));
    // Exactly once and in send order, per conversation, as the owner (always a member) sees it.
    for (const [conversation, sent] of sentBodies) {
      const bodies = sent.filter((body) => !refused.has(body));
      const owner = owners[conversations.indexOf(conversation)] ?? bob;
      const onServer = (h.server.truth(owner).messages.get(conversation) ?? [])
        .filter((m) => m.senderId === h.userId)
        .map((m) => m.body ?? `(deleted ${m.seq})`);
      const deleted = onServer.filter((b) => b.startsWith('(deleted')).length;
      expect(onServer.length).toBe(bodies.length);
      if (deleted === 0) expect(onServer).toEqual(bodies);
      const live = onServer.filter((b) => !b.startsWith('(deleted'));
      expect(live).toEqual(bodies.filter((b) => live.includes(b)));
    }
  } finally {
    h.dispose();
  }
}
