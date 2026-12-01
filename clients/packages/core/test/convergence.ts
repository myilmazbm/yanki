import fc from 'fast-check';
import { expect } from 'vitest';
import type { FakeChatActor, FakeMessageJson, FakeTruth } from '@yanki/test-utils';
import { allowedMyReaction } from '@yanki/test-utils';
import type { StoredMessage } from '../src/index.js';
import { myReaction } from '../src/sync/rules.js';
import { derivedThread, derivedThreads } from '../src/store/views.js';
import type { ChatHarness, ChatHarnessOptions, ClientView } from './chat-harness.js';
import { clientView, createChatHarness, divergence, watermarkViolations } from './chat-harness.js';

/**
 * Exit criterion 2 (docs/m2-plan.md §1.3; docs/m3-plan.md §1.3 item 2), client side: under random
 * loss, duplication and reordering of the live path, outbound queue overflows, late replies,
 * frames the client does not know, a rollback of the node below feature level 3, dropped
 * connections, failing HTTP calls and client crashes, the client's committed state converges to
 * the server's, judged by the protocol's rules: the message state including every M3 field, the
 * derived thread summary ("Thread (T1)" rule 3), "my reaction" by the oracle `allowedMyReaction`,
 * the mention counter, the everyone indicator and the unread count by their client formulas. The
 * operation queue loses, duplicates or reorders nothing: every send lands exactly once and in
 * order, the last edit and the last reaction of each message are what the server holds.
 *
 * The property runs in `convergence.property.test.ts`; the IndexedDB adapter runs it on its own
 * store (`@yanki/storage-idb`). A failure prints fast-check's seed and path; set
 * `YANKI_PROPERTY_SEED` and `YANKI_PROPERTY_PATH` to replay exactly that run.
 */

export type Command =
  | { kind: 'other-send'; conversation: number; actor: number }
  | { kind: 'other-delete'; conversation: number; actor: number; pick: number }
  | { kind: 'other-edit'; conversation: number; actor: number; pick: number }
  | {
      kind: 'other-react';
      conversation: number;
      actor: number;
      pick: number;
      emoji: number;
      add: boolean;
    }
  | { kind: 'other-reply'; conversation: number; actor: number; pick: number }
  | { kind: 'other-mention'; conversation: number; actor: number; everyone: boolean }
  | { kind: 'client-send'; conversation: number }
  | { kind: 'client-delete'; conversation: number; pick: number }
  | { kind: 'client-edit'; conversation: number; pick: number }
  | { kind: 'client-send-edit'; conversation: number }
  | { kind: 'client-react'; conversation: number; pick: number; emoji: number; add: boolean }
  | { kind: 'client-reply'; conversation: number; pick: number }
  | { kind: 'client-mention'; conversation: number; everyone: boolean }
  | { kind: 'client-thread'; conversation: number; pick: number }
  | { kind: 'client-jump'; conversation: number; pick: number }
  | { kind: 'new-group'; actor: number }
  | { kind: 'membership'; conversation: number; includeHistory: boolean }
  | { kind: 'audit' }
  | { kind: 'level' }
  | { kind: 'drop' }
  | { kind: 'crash' }
  | { kind: 'wait'; ms: number };

/** A few emojis of the standard set. */
const EMOJIS = ['👍', '🎉', '😀'] as const;

const conversation = fc.nat(3);
const actor = fc.nat(1);
const pick = fc.nat(50);
const emoji = fc.nat(EMOJIS.length - 1);

export const command: fc.Arbitrary<Command> = fc.oneof(
  {
    weight: 6,
    arbitrary: fc.record({ kind: fc.constant('other-send' as const), conversation, actor }),
  },
  {
    weight: 2,
    arbitrary: fc.record({ kind: fc.constant('other-delete' as const), conversation, actor, pick }),
  },
  {
    weight: 2,
    arbitrary: fc.record({ kind: fc.constant('other-edit' as const), conversation, actor, pick }),
  },
  {
    weight: 3,
    arbitrary: fc.record({
      kind: fc.constant('other-react' as const),
      conversation,
      actor,
      pick,
      emoji,
      add: fc.boolean(),
    }),
  },
  {
    weight: 2,
    arbitrary: fc.record({ kind: fc.constant('other-reply' as const), conversation, actor, pick }),
  },
  {
    weight: 2,
    arbitrary: fc.record({
      kind: fc.constant('other-mention' as const),
      conversation,
      actor,
      everyone: fc.boolean(),
    }),
  },
  { weight: 4, arbitrary: fc.record({ kind: fc.constant('client-send' as const), conversation }) },
  {
    weight: 1,
    arbitrary: fc.record({ kind: fc.constant('client-delete' as const), conversation, pick }),
  },
  {
    weight: 2,
    arbitrary: fc.record({ kind: fc.constant('client-edit' as const), conversation, pick }),
  },
  {
    weight: 1,
    arbitrary: fc.record({ kind: fc.constant('client-send-edit' as const), conversation }),
  },
  {
    weight: 3,
    arbitrary: fc.record({
      kind: fc.constant('client-react' as const),
      conversation,
      pick,
      emoji,
      add: fc.boolean(),
    }),
  },
  {
    weight: 2,
    arbitrary: fc.record({ kind: fc.constant('client-reply' as const), conversation, pick }),
  },
  {
    weight: 1,
    arbitrary: fc.record({
      kind: fc.constant('client-mention' as const),
      conversation,
      everyone: fc.boolean(),
    }),
  },
  {
    weight: 1,
    arbitrary: fc.record({ kind: fc.constant('client-thread' as const), conversation, pick }),
  },
  {
    weight: 1,
    arbitrary: fc.record({ kind: fc.constant('client-jump' as const), conversation, pick }),
  },
  { weight: 1, arbitrary: fc.record({ kind: fc.constant('new-group' as const), actor }) },
  {
    weight: 1,
    arbitrary: fc.record({
      kind: fc.constant('membership' as const),
      conversation,
      includeHistory: fc.boolean(),
    }),
  },
  { weight: 1, arbitrary: fc.constant({ kind: 'audit' as const }) },
  { weight: 1, arbitrary: fc.constant({ kind: 'level' as const }) },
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

/** fast-check's replay parameters from the environment (a failure prints them). */
export function replayParameters(): { seed?: number; path?: string } {
  const seed = process.env.YANKI_PROPERTY_SEED;
  const path = process.env.YANKI_PROPERTY_PATH;
  return {
    ...(seed === undefined ? {} : { seed: Number(seed) }),
    ...(path === undefined ? {} : { path }),
  };
}

/** JSON with bigints as decimal strings, for comparing derived values. */
function canonical(value: unknown): string {
  return JSON.stringify(value, (_key, v: unknown) => (typeof v === 'bigint' ? v.toString() : v));
}

/** Fails with every problem listed (an empty list passes). */
function none(problems: readonly string[]): void {
  if (problems.length > 0) throw new Error(problems.join('\n'));
}

/** The M3 comparisons that `divergence` (M2) does not make. */
/**
 * Where a rollback below level 3 happened, `exempt` holds, per conversation, the highest seq and
 * rev at the upgrade back: a state the client read from the M2 node lacks the M3 fields and stays
 * so until the message changes again ("Eksik alan varsayılandır", not marked, not reloaded).
 */
type Exempt = Map<string, { seq: bigint; rev: bigint }>;

async function m3Divergence(
  h: ChatHarness,
  truth: FakeTruth,
  view: ClientView,
  exempt: Exempt,
): Promise<string[]> {
  const problems: string[] = [];
  for (const row of truth.conversations) {
    const id = String(row.id);
    const c = view.conversations.get(id);
    if (c === undefined) continue;
    const server = new Map((truth.messages.get(id) ?? []).map((m) => [m.id, m] as const));
    const held = view.messages.get(id) ?? [];
    const locals = await h.storage.getMessageLocals(held.map((m) => m.id));
    // The views derive every summary of a rebuild from one read; it must agree with rule 3 per root.
    const threads = await derivedThreads(
      h.client.engine,
      c,
      held.map((root, index) => ({ root, base: locals[index]?.threadBase })),
    );
    for (const [index, m] of held.entries()) {
      const s = server.get(m.id);
      if (s === undefined) continue;
      const where = `${id}: seq ${s.seq}`;
      const old = exempt.get(id);
      if (old !== undefined && BigInt(s.seq) <= old.seq && BigInt(s.rev ?? '0') <= old.rev)
        continue;
      if (m.parentId !== s.parentId) problems.push(`${where} parentId differs`);
      if ((m.editedAt !== undefined) !== (s.editedAt !== undefined))
        problems.push(`${where} editedAt differs`);
      if ((m.deletedByModerator ?? false) !== (s.deletedByModerator ?? false))
        problems.push(`${where} deletedByModerator differs`);
      const mentions =
        s.mentions === undefined ? undefined : JSON.stringify(s.mentions.userIds ?? []);
      if (JSON.stringify(m.mentions?.userIds) !== mentions)
        problems.push(`${where} mentions differ`);
      if ((m.mentions?.everyone ?? false) !== (s.mentions?.everyone ?? false))
        problems.push(`${where} everyone differs`);
      const summary = (s.reactions ?? []).map((g) => ({
        emoji: g.emoji,
        count: g.count,
        userIds: g.userIds ?? [],
      }));
      if (JSON.stringify(m.reactions ?? []) !== JSON.stringify(summary))
        problems.push(`${where} reactions differ`);
      const local = locals[index];
      // "Benim tepkim", judged by the oracle at the rev the client holds (= the server's).
      for (const e of EMOJIS) {
        const state = myReaction(m, local, h.userId, e);
        if (!allowedMyReaction(s, h.userId, e).has(state))
          problems.push(`${where} my reaction ${e} is ${state}`);
      }
      // "Thread (T1)" rule 3: the derived summary equals the server's unless only the base shows.
      // A root of the rollback window is not judged: its replies read from the M2 node lack
      // `parentId`. Without a base nothing is shown (no source carried a summary), which the
      // rule allows.
      const rolledBack = old !== undefined && BigInt(s.seq) <= old.seq;
      if (s.parentId === undefined && s.thread !== undefined && !rolledBack) {
        const { thread, stale } = await derivedThread(h.client.engine, c, m, local?.threadBase);
        const shared = threads.get(m.id) ?? {};
        if (canonical(shared) !== canonical({ thread, stale }))
          problems.push(`${where} the shared read derives another summary`);
        const replyCount = s.thread.replyCount ?? 0;
        const lastReplySeq = BigInt(s.thread.lastReplySeq ?? '0');
        if (thread === undefined) {
          // nothing shown
        } else if (stale === true) {
          if (thread.lastReplySeq > lastReplySeq) problems.push(`${where} stale base ahead`);
        } else if (thread.replyCount !== replyCount || thread.lastReplySeq !== lastReplySeq) {
          problems.push(
            `${where} thread ${thread.replyCount.toString()}/${thread.lastReplySeq.toString()} != ${replyCount.toString()}/${lastReplySeq.toString()}`,
          );
        }
      }
    }
  }
  return problems;
}

/** The mention counter, the everyone indicator and the unread count against the server. */
function counterDivergence(h: ChatHarness, truth: FakeTruth, exempt: Exempt): string[] {
  const problems: string[] = [];
  for (const row of truth.conversations) {
    const id = String(row.id);
    const shown = h.client.store.conversation(id);
    const c = h.client.engine.conversation(id);
    if (shown === undefined || c === undefined) continue;
    const mentionCount = Number(row.mentionCount ?? 0);
    if (shown.mentionCount !== mentionCount)
      problems.push(
        `${id}: mentionCount ${shown.mentionCount.toString()} != ${mentionCount.toString()}`,
      );
    const lastRead = BigInt(String(row.lastReadSeq));
    const messages = truth.messages.get(id) ?? [];
    const everyoneSeq = BigInt(typeof row.lastEveryoneSeq === 'string' ? row.lastEveryoneSeq : '0');
    const atE = messages.find((m) => BigInt(m.seq) === everyoneSeq);
    const everyone = everyoneSeq > lastRead && atE?.senderId !== h.userId;
    if (shown.everyoneMention !== everyone) problems.push(`${id}: everyone indicator differs`);
    // The unread formula is exact when every seq above the cursor is held (T1).
    // Replies read from an M2 node during a rollback lack parentId and count as unread.
    const old = exempt.get(id);
    if (lastRead >= c.historyFrontier && (old === undefined || lastRead >= old.seq)) {
      const unread = messages.filter(
        (m: FakeMessageJson) =>
          BigInt(m.seq) > lastRead && m.parentId === undefined && m.senderId !== h.userId,
      ).length;
      if (shown.unread !== BigInt(unread))
        problems.push(`${id}: unread ${shown.unread.toString()} != ${unread.toString()}`);
    }
  }
  return problems;
}

/** One run of the property: the commands under chaos, then the convergence checks. */
export async function runConvergence(
  seed: number,
  commands: readonly Command[],
  options: Pick<ChatHarnessOptions, 'openStorage'> = {},
): Promise<void> {
  const h = createChatHarness({
    ...options,
    seed,
    chaos: {
      loss: 0.2,
      duplicate: 0.2,
      reorder: 0.25,
      httpFailure: 0.15,
      overflow: 0.05,
      ackLate: 0.3,
      liveThread: 0.5,
      unknownFrames: 0.05,
    },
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
    const own = new Map<string, string[]>(); // `${actor}|${conversation}` → message ids
    const sent = new Map<string, string[]>(); // conversation → client clientMsgIds, send order
    const edits = new Map<string, string>(); // message id → the client's last edit body
    const sendEdits = new Map<string, string>(); // clientMsgId → the body after its edit
    const exempt: Exempt = new Map();
    const reactions = new Map<string, boolean>(); // `${message id}|${emoji}` → last op was add
    let counter = 0;
    let level = 3;
    const audits: Awaited<ReturnType<typeof h.client.runLossAudit>>[] = [];
    /** The node is back at level 3: what was read from the M2 node keeps its defaults. */
    const recordUpgrade = (): void => {
      for (const row of h.server.truth(h.userId).conversations) {
        const before = exempt.get(String(row.id));
        const seq = BigInt(String(row.lastSeq));
        const rev = BigInt(String(row.lastRev));
        exempt.set(String(row.id), {
          seq: before !== undefined && before.seq > seq ? before.seq : seq,
          rev: before !== undefined && before.rev > rev ? before.rev : rev,
        });
      }
    };
    await h.start();

    const serverMessages = (userId: string, c: string): FakeMessageJson[] =>
      h.server.truth(userId).messages.get(c) ?? [];
    const quietly = (run: () => void): void => {
      try {
        run();
      } catch {
        // Refused (a deleted target, the node below level 3): nothing changed.
      }
    };
    const clientSend = async (
      c: string,
      body: string,
      extras?: Parameters<typeof h.client.send>[3],
    ): Promise<string> => {
      const clientMsgId = await h.client.send(c, body, '', extras);
      sent.set(c, [...(sent.get(c) ?? []), clientMsgId]);
      return clientMsgId;
    };
    const heldMessages = async (c: string): Promise<StoredMessage[]> =>
      (await h.client.listMessages(c, { limit: 1_000 })).filter((m) => m.deletedAt === undefined);

    for (const step of commands) {
      const c =
        conversations[('conversation' in step ? step.conversation : 0) % conversations.length] ??
        '';
      const who = 'actor' in step ? (actors[step.actor] ?? actors[0]) : undefined;
      switch (step.kind) {
        case 'other-send': {
          if (who === undefined) break;
          counter += 1;
          const { id } = who.send(c, `other ${counter.toString()}`);
          const key = `${who.userId}|${c}`;
          own.set(key, [...(own.get(key) ?? []), id]);
          break;
        }
        case 'other-delete':
        case 'other-edit': {
          if (who === undefined) break;
          const ids = own.get(`${who.userId}|${c}`) ?? [];
          const id = ids[step.pick % Math.max(1, ids.length)];
          if (id === undefined) break;
          counter += 1;
          if (step.kind === 'other-delete') quietly(() => who.delete(c, id));
          else quietly(() => who.edit(c, id, `edited by other ${counter.toString()}`));
          break;
        }
        case 'other-react': {
          if (who === undefined) break;
          const all = serverMessages(who.userId, c).filter((m) => m.deletedAt === undefined);
          const target = all[step.pick % Math.max(1, all.length)];
          const e = EMOJIS[step.emoji] ?? '👍';
          if (target === undefined) break;
          quietly(() => (step.add ? who.react(c, target.id, e) : who.unreact(c, target.id, e)));
          break;
        }
        case 'other-reply': {
          if (who === undefined) break;
          const roots = serverMessages(who.userId, c).filter((m) => m.parentId === undefined);
          const root = roots[step.pick % Math.max(1, roots.length)];
          if (root === undefined) break;
          counter += 1;
          quietly(() => who.send(c, `reply ${counter.toString()}`, { parentId: root.id }));
          break;
        }
        case 'other-mention': {
          if (who === undefined) break;
          counter += 1;
          quietly(() =>
            who.send(c, `<@${h.userId}> ${counter.toString()}`, {
              mentions: [h.userId],
              everyone: step.everyone,
            }),
          );
          break;
        }
        case 'client-send': {
          if (removed.has(c)) break;
          counter += 1;
          await clientSend(c, `client ${counter.toString()}`);
          break;
        }
        case 'client-send-edit': {
          if (removed.has(c)) break;
          counter += 1;
          const clientMsgId = await clientSend(c, `client ${counter.toString()}`);
          const body = `client ${counter.toString()} edited`;
          await h.client.editMessage(c, { clientMsgId }, body);
          sendEdits.set(clientMsgId, body);
          break;
        }
        case 'client-delete': {
          const mine = (await heldMessages(c)).filter((m) => m.senderId === h.userId);
          const target = mine[step.pick % Math.max(1, mine.length)];
          if (target !== undefined) await h.client.deleteMessage(c, target.id);
          break;
        }
        case 'client-edit': {
          if (removed.has(c)) break;
          const mine = (await heldMessages(c)).filter((m) => m.senderId === h.userId);
          const target = mine[step.pick % Math.max(1, mine.length)];
          if (target === undefined) break;
          counter += 1;
          const body = `client edit ${counter.toString()}`;
          await h.client.editMessage(c, { messageId: target.id }, body);
          edits.set(target.id, body);
          sendEdits.delete(target.clientMsgId); // this edit comes after the send's own

          break;
        }
        case 'client-react': {
          if (removed.has(c)) break;
          const all = await heldMessages(c);
          const target = all[step.pick % Math.max(1, all.length)];
          const e = EMOJIS[step.emoji] ?? '👍';
          if (target === undefined) break;
          if (step.add) await h.client.addReaction(c, { messageId: target.id }, e);
          else await h.client.removeReaction(c, { messageId: target.id }, e);
          reactions.set(`${target.id}|${e}`, step.add);
          break;
        }
        case 'client-reply': {
          if (removed.has(c)) break;
          const roots = (await heldMessages(c)).filter((m) => m.parentId === undefined);
          const root = roots[step.pick % Math.max(1, roots.length)];
          if (root === undefined) break;
          counter += 1;
          await clientSend(c, `client reply ${counter.toString()}`, { parentId: root.id });
          break;
        }
        case 'client-mention': {
          if (removed.has(c)) break;
          counter += 1;
          await clientSend(c, `<@${bob}> client ${counter.toString()}`, {
            mentions: { userIds: [bob], everyone: step.everyone },
          });
          break;
        }
        case 'client-thread': {
          // A thread page: states by the rev rule, no watermark moves (T1).
          const roots = (await heldMessages(c)).filter((m) => m.parentId === undefined);
          const root = roots[step.pick % Math.max(1, roots.length)];
          if (root !== undefined) await h.client.loadThread(c, root.id).catch(() => undefined);
          break;
        }
        case 'client-jump': {
          // Jump to a seq (P19 f): below the frontier it is a detached range.
          const last = h.client.engine.conversation(c)?.lastSeq ?? 0n;
          if (last > 0n)
            await h.client
              .loadAround(c, BigInt(step.pick % Number(last)) + 1n, 'around', 4)
              .catch(() => undefined);
          break;
        }
        case 'new-group': {
          const owner = who?.userId ?? bob;
          conversations.push(h.server.createGroup(owner, [h.userId, bob, carol]));
          owners.push(owner);
          break;
        }
        case 'membership': {
          // The owner removes the client, or adds it back (K7: with or without the history).
          const index = step.conversation % conversations.length;
          const owner = owners[index] ?? bob;
          if (removed.delete(c)) {
            h.server.addMembers(owner, c, [h.userId], step.includeHistory);
          } else {
            h.server.removeMember(owner, c, h.userId);
            removed.add(c);
          }
          break;
        }
        case 'audit': {
          // The loss audit under disorder (T12): it compares only where the client caught up, so
          // a correct client never reports a lasting difference.
          const result = await h.client.runLossAudit().catch(() => undefined);
          if (result !== undefined) audits.push(result);
          break;
        }
        case 'level':
          // A rollback to an M2 node, or the upgrade back (T8, P1): M3 requests wait meanwhile.
          level = level === 3 ? 2 : 3;
          if (level === 3) recordUpgrade();
          h.server.setFeatureLevel(level);
          break;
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
      none(watermarkViolations(h.server.truth(h.userId), await clientView(h.storage)));
    }

    if (level !== 3) {
      h.server.setFeatureLevel(3);
      recordUpgrade();
    }
    // Quiet for 30 s (well before the periodic reconciliation): every hole the client could
    // see is filled over HTTP by then (rule 4).
    h.server.chaos = {};
    h.server.releaseHeld();
    await h.advance(30_000);
    for (const view of (await clientView(h.storage)).conversations.values()) {
      if (view.synced)
        expect({ id: view.id, seq: view.seqApplied, rev: view.revApplied }).toEqual({
          id: view.id,
          seq: [],
          rev: [],
        });
    }

    await h.quiesce();
    const truth = h.server.truth(h.userId);
    const view = await clientView(h.storage);
    none(divergence(truth, view));
    none(await m3Divergence(h, truth, view, exempt));

    // The loss audit after quiesce: every conversation compares and matches.
    const final = await h.client.runLossAudit();
    audits.push(final);
    expect({ mismatches: final.mismatches, reported: final.reported }).toEqual({
      mismatches: 0,
      reported: true,
    });
    none(
      h.clientErrors
        .filter((report) => report.kind === 'audit_mismatch')
        .map((report) => `audit_mismatch reported: ${JSON.stringify(report)}`),
    );
    // One completion report per run that says it reported.
    expect(h.clientErrors.filter((report) => report.kind === 'audit_completed')).toHaveLength(
      audits.filter((a) => a.reported).length,
    );
    for (const a of audits) expect(a.mismatches).toBe(0);

    // The queue: nothing left pending; a refusal only because the target went away.
    const operations = await h.storage.listOperations();
    none(
      operations
        .filter((op) => op.state !== 'failed')
        .map(
          (op) =>
            `${op.kind} ${op.state} ${op.conversationId} ${op.messageId ?? op.clientMsgId ?? ''}`,
        ),
    );
    for (const op of operations) expect(op.error).toBe('ERROR_CODE_NOT_FOUND');
    const failedOps = new Set(operations.map((op) => `${op.messageId ?? ''}|${op.kind}`));
    const failed = (await h.storage.listOutbox()).filter((entry) => entry.state === 'failed');
    for (const entry of failed) expect(entry.error).toBe('ERROR_CODE_NOT_FOUND');
    const refused = new Set(failed.map((entry) => entry.clientMsgId));
    // Exactly once and in send order, per conversation, as the owner (always a member) sees it.
    for (const [c, ids] of sent) {
      const expected = ids.filter((id) => !refused.has(id));
      const owner = owners[conversations.indexOf(c)] ?? bob;
      const onServer = (h.server.truth(owner).messages.get(c) ?? []).filter(
        (m) => m.senderId === h.userId,
      );
      expect(onServer.map((m) => m.clientMsgId)).toEqual(expected);
      // An edit of a send lands, whether it rewrote the entry or followed it.
      for (const m of onServer) {
        const body = sendEdits.get(m.clientMsgId);
        if (body !== undefined && m.deletedAt === undefined && !failedOps.has(`${m.id}|edit`))
          expect(m.body).toBe(body);
      }
    }
    // The last edit and the last reaction of each message are the server's (rules 2 and 5).
    const everything = new Map<string, FakeMessageJson>();
    for (const list of truth.messages.values()) for (const m of list) everything.set(m.id, m);
    for (const [id, body] of edits) {
      const m = everything.get(id);
      if (m === undefined || m.deletedAt !== undefined || failedOps.has(`${id}|edit`)) continue;
      expect(m.body).toBe(body);
    }
    for (const [key, add] of reactions) {
      const [id = '', e = ''] = key.split('|');
      const m = everything.get(id);
      const kind = add ? 'addReaction' : 'removeReaction';
      if (m === undefined || m.deletedAt !== undefined || failedOps.has(`${id}|${kind}`)) continue;
      expect({ key, mine: (truth.myReactions.get(id) ?? []).includes(e) }).toEqual({
        key,
        mine: add,
      });
    }

    // The client formulas between two /sync reads: mentions and replies arrive live only.
    for (const c of conversations) {
      if (removed.has(c)) continue;
      counter += 1;
      actors[0]?.send(c, `<@${h.userId}> late ${counter.toString()}`, {
        mentions: [h.userId],
        everyone: true,
      });
      const roots = serverMessages(bob, c).filter((m) => m.parentId === undefined);
      const root = roots[0];
      if (root !== undefined)
        actors[1]?.send(c, `late reply ${counter.toString()}`, { parentId: root.id });
    }
    await h.advance(2_000);
    none(counterDivergence(h, h.server.truth(h.userId), exempt));
  } finally {
    h.dispose();
  }
}
