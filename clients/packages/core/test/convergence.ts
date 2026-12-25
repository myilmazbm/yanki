import fc from 'fast-check';
import { expect } from 'vitest';
import type {
  FakeChatActor,
  FakeChatChaos,
  FakeChatEvent,
  FakeMessageJson,
  FakeTruth,
} from '@yanki/test-utils';
import { allowedMyReaction } from '@yanki/test-utils';
import { UNKNOWN_MESSAGE_KIND } from '../src/index.js';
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
 * the mention counter, the everyone indicator and the unread count by their client formulas
 * (reads to the end on this device and on another, the user's own roots from either, and `/sync`
 * rows before and after them, interleaved; the unread count across jumps and thread pages). The
 * operation queue loses, duplicates or reorders nothing: every send lands exactly once and in
 * order, the last edit and the last reaction of each message are what the server holds; a failed
 * edit, delete or reaction leaves the queue and is reported once, a failed send stays. A message
 * of a kind no client knows (a newer node's, written by name) is held as unsupported.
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
  | { kind: 'other-future-kind'; conversation: number; actor: number }
  | { kind: 'client-send'; conversation: number }
  | { kind: 'client-delete'; conversation: number; pick: number }
  | { kind: 'client-edit'; conversation: number; pick: number }
  | { kind: 'client-send-edit'; conversation: number }
  | { kind: 'client-react'; conversation: number; pick: number; emoji: number; add: boolean }
  | { kind: 'client-reply'; conversation: number; pick: number }
  | { kind: 'client-mention'; conversation: number; everyone: boolean }
  | { kind: 'client-thread'; conversation: number; pick: number }
  | { kind: 'client-jump'; conversation: number; pick: number }
  | { kind: 'client-read'; conversation: number }
  | { kind: 'device-read'; conversation: number }
  | { kind: 'device-send'; conversation: number }
  | { kind: 'new-group'; actor: number }
  | { kind: 'membership'; conversation: number; includeHistory: boolean }
  | { kind: 'audit' }
  | { kind: 'level' }
  | { kind: 'drop' }
  | { kind: 'crash' }
  | { kind: 'wait'; ms: number };

/** A few emojis of the standard set. */
const EMOJIS = ['👍', '🎉', '😀'] as const;
/** A `MessageKind` name a newer node might write; this client does not know it (P1). */
const FUTURE_KIND = 'MESSAGE_KIND_FROM_THE_FUTURE';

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
  {
    weight: 1,
    arbitrary: fc.record({ kind: fc.constant('other-future-kind' as const), conversation, actor }),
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
  { weight: 2, arbitrary: fc.record({ kind: fc.constant('client-read' as const), conversation }) },
  { weight: 1, arbitrary: fc.record({ kind: fc.constant('device-read' as const), conversation }) },
  { weight: 1, arbitrary: fc.record({ kind: fc.constant('device-send' as const), conversation }) },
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
      // The only kind the fake writes is one no client knows: held as unsupported.
      const kind = s.kind === undefined ? undefined : UNKNOWN_MESSAGE_KIND;
      if (m.kind !== kind) problems.push(`${where} kind ${String(m.kind)} != ${String(kind)}`);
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
    // The unread formula ("Okunmamış sayısı (istemci)"): the server's upper bound less the
    // replies and own messages above the cursor held in the contiguous window (H, W] only (P19 f,
    // P20 bf): what a detached range or a thread page holds below H does not count. With the
    // cursor at or above H it is the exact count. Replies read from an M2 node during a rollback
    // lack parentId and count as unread.
    const old = exempt.get(id);
    if (old === undefined || lastRead >= old.seq) {
      const lastSeq = BigInt(String(row.lastSeq));
      const end = lastSeq > c.seqWatermark ? lastSeq : c.seqWatermark;
      const low = lastRead > c.historyFrontier ? lastRead : c.historyFrontier;
      const excluded = messages.filter((m: FakeMessageJson) => {
        const seq = BigInt(m.seq);
        return (
          seq > low &&
          seq <= c.seqWatermark &&
          (m.parentId !== undefined || m.senderId === h.userId)
        );
      }).length;
      const upper = end > lastRead ? end - lastRead : 0n;
      const unread = upper > BigInt(excluded) ? upper - BigInt(excluded) : 0n;
      if (shown.unread !== unread)
        problems.push(`${id}: unread ${shown.unread.toString()} != ${unread.toString()}`);
    }
  }
  return problems;
}

/** What a run of the property can be asked to report besides passing. */
export interface ConvergenceOptions extends Pick<ChatHarnessOptions, 'openStorage'> {
  /**
   * Every fault decision of the fake server, synchronously, with the harness: the client's state
   * at that instant can be read (which operations are in the queue when a reply is dropped).
   */
  onFault?: (event: FakeChatEvent, h: ChatHarness) => void;
  /** Fault rates instead of the property's own (a test that needs some fault more often). */
  chaos?: FakeChatChaos;
}

/** One run of the property: the commands under chaos, then the convergence checks. */
export async function runConvergence(
  seed: number,
  commands: readonly Command[],
  options: ConvergenceOptions = {},
): Promise<void> {
  const { onFault, chaos, ...harness } = options;
  const observed: { h?: ChatHarness } = {};
  const h = createChatHarness({
    ...harness,
    ...(onFault === undefined
      ? {}
      : {
          onFault: (event: FakeChatEvent): void => {
            if (observed.h !== undefined) onFault(event, observed.h);
          },
        }),
    seed,
    chaos: chaos ?? {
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
  observed.h = h;
  try {
    const bob = h.server.addUser('bob');
    const carol = h.server.addUser('carol');
    const actors: FakeChatActor[] = [h.server.actor(bob), h.server.actor(carol)];
    // The user's other device: reads and roots of its own reach the client as events (T4).
    const device = h.server.actor(h.userId);
    const deviceIds = new Set<string>(); // messages the other device sent
    const conversations = [
      h.server.createGroup(bob, [h.userId, carol], 'Ekip'),
      h.server.createGroup(carol, [h.userId, bob]),
    ];
    const owners = [bob, carol];
    const removed = new Set<string>(); // conversations the client was removed from
    const own = new Map<string, string[]>(); // `${actor}|${conversation}` → message ids
    const sent = new Map<string, string[]>(); // conversation → client clientMsgIds, send order
    /**
     * Sends that may leave the queue with their conversation: not on the server when the client was
     * removed from it, and the server answered one process two `/sync` requests before the client was
     * added back ("Outbox kuralları (T11)": two answers in a row). With fewer they must go out.
     */
    const mayGo = new Set<string>();
    /**
     * Likewise the edits that wait for a send's id: they leave with its entry, which may still be in
     * the queue although the server holds the message (its `Ack` was lost).
     */
    const editMayGo = new Set<string>();
    /**
     * Per conversation the client is removed from: both, `syncsServed` at the removal or the last
     * crash since (a new process counts anew), and whether some process had two answers.
     */
    const atRemoval = new Map<
      string,
      { sends: string[]; queued: string[]; syncs: number; twice: boolean }
    >();
    const countAnswers = (before: { syncs: number; twice: boolean }): boolean => {
      before.twice ||= h.syncsServed - before.syncs >= 2;
      return before.twice;
    };
    const settleRemoval = (c: string): void => {
      const before = atRemoval.get(c);
      atRemoval.delete(c);
      if (before === undefined || !countAnswers(before)) return;
      for (const id of before.sends) mayGo.add(id);
      for (const id of before.queued) editMayGo.add(id);
    };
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
    /**
     * A loss audit; timers due now run meanwhile (a difference goes through the engine's
     * reconciliation, which is timer-driven). After 20 steps at the same instant the clock moves
     * 1 s per step while the audit has not finished, whatever it waits on (a `/sync` retry, a
     * request timeout, a fill or operation retry), for at most 180 s: those timers can fire
     * during an audit command.
     */
    const runAudit = async (): Promise<Awaited<ReturnType<typeof h.client.runLossAudit>>> => {
      const state = { done: false };
      const run = h.client.runLossAudit().finally(() => {
        state.done = true;
      });
      for (let i = 0; i < 200 && !state.done; i += 1) await h.advance(i < 20 ? 0 : 1_000);
      return run;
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
        case 'other-future-kind': {
          if (who === undefined) break;
          counter += 1;
          quietly(() => {
            const { id } = who.send(c, `future ${counter.toString()}`, { kind: FUTURE_KIND });
            const key = `${who.userId}|${c}`;
            own.set(key, [...(own.get(key) ?? []), id]);
          });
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
        case 'client-read': {
          // Read to what this device holds (a reset point of the mention counter on the Ack, T4).
          const w = h.client.engine.conversation(c)?.seqWatermark ?? 0n;
          if (removed.has(c) || w === 0n) break;
          h.client.markRead(c, w);
          break;
        }
        case 'device-read': {
          // Another device reads to the end: ReadUpdated here, a reset point (T4 base source 2 a).
          if (removed.has(c)) break;
          const row = h.server.truth(h.userId).conversations.find((r) => String(r.id) === c);
          const last = Number(row?.lastSeq ?? 0);
          if (last > 0) {
            quietly(() => {
              device.markRead(c, last);
            });
          }
          break;
        }
        case 'device-send': {
          // An own root from another device: the read cursor and a reset point (T4 source 2 b).
          if (removed.has(c)) break;
          counter += 1;
          quietly(() => deviceIds.add(device.send(c, `device ${counter.toString()}`).id));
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
            settleRemoval(c);
            h.server.addMembers(owner, c, [h.userId], step.includeHistory);
          } else {
            const stored = new Set(serverMessages(owner, c).map((m) => m.clientMsgId));
            atRemoval.set(c, {
              sends: (sent.get(c) ?? []).filter((id) => !stored.has(id)),
              queued: (await h.storage.listOutbox()).map((entry) => entry.clientMsgId),
              syncs: h.syncsServed,
              twice: false,
            });
            h.server.removeMember(owner, c, h.userId);
            removed.add(c);
          }
          break;
        }
        case 'audit': {
          // The loss audit under disorder (T12): it compares only where the client caught up, so
          // a correct client never reports a lasting difference.
          const result = await runAudit().catch(() => undefined);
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
          for (const before of atRemoval.values()) {
            countAnswers(before);
            before.syncs = h.syncsServed;
          }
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
    // Nothing reads again here: a MarkRead lost between the local write and the Ack (a crash, a
    // dropped connection) reaches the server only through the engine's healing (a `/sync` row
    // below the local cursor sends it again), which the comparisons below judge.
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
    const final = await runAudit();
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

    // The queue: nothing left, a failed operation included (T14 rule 5, P20 be); a refusal only
    // because the target went away, reported through operationFailed. A failed send stays.
    const operations = await h.storage.listOperations();
    none(
      operations.map(
        (op) =>
          `left in the queue: ${op.kind} ${op.state} ${op.conversationId} ${op.messageId ?? op.clientMsgId ?? ''}`,
      ),
    );
    for (const failure of h.operationFailures) expect(failure.code).toBe('ERROR_CODE_NOT_FOUND');
    const failedOps = new Set(
      h.operationFailures
        .filter((failure) => failure.kind !== 'send')
        .flatMap((failure) => [
          `${failure.messageId ?? ''}|${failure.kind}`,
          `${failure.clientMsgId ?? ''}|${failure.kind}`,
        ]),
    );
    const failed = (await h.storage.listOutbox()).filter((entry) => entry.state === 'failed');
    for (const entry of failed) expect(entry.error).toBe('ERROR_CODE_NOT_FOUND');
    // Signing out would lose exactly the failed sends (they wait for the user).
    expect(h.client.hasPendingOperations()).toBe(failed.length > 0);
    for (const c of removed) settleRemoval(c);
    const refused = new Set(failed.map((entry) => entry.clientMsgId));
    // Exactly once and in send order, per conversation, as the owner (always a member) sees it.
    for (const [c, ids] of sent) {
      const owner = owners[conversations.indexOf(c)] ?? bob;
      const onServer = (h.server.truth(owner).messages.get(c) ?? []).filter(
        (m) => m.senderId === h.userId && !deviceIds.has(m.id),
      );
      const stored = new Set(onServer.map((m) => m.clientMsgId));
      const expected = ids.filter((id) => !refused.has(id) && (stored.has(id) || !mayGo.has(id)));
      expect(onServer.map((m) => m.clientMsgId)).toEqual(expected);
      // An edit of a send lands, whether it rewrote the entry or followed it.
      for (const m of onServer) {
        const body = sendEdits.get(m.clientMsgId);
        if (
          body !== undefined &&
          m.deletedAt === undefined &&
          !editMayGo.has(m.clientMsgId) &&
          !failedOps.has(`${m.id}|edit`) &&
          !failedOps.has(`${m.clientMsgId}|edit`)
        )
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

    // Jumps below the history frontier and thread pages change no count (P19 f, P20 bf): the
    // unread count stays, and the formula over the window still holds. Not where a rollback left
    // replies without parentId above the cursor: a page read at level 3 heals those.
    for (const c of conversations) {
      const before = h.client.store.conversation(c);
      const frontier = h.client.engine.conversation(c)?.historyFrontier ?? 0n;
      if (removed.has(c) || before === undefined || frontier === 0n) continue;
      const old = exempt.get(c);
      if (old !== undefined && before.lastReadSeq < old.seq) continue;
      // Pages of four that end below H (a page reaching the window would merge into it).
      for (let seq = 2n; seq + 2n < frontier; seq += 7n)
        await h.client.loadAround(c, seq, 'around', 4).catch(() => undefined);
      const roots = serverMessages(h.userId, c).filter(
        (m) => m.parentId === undefined && BigInt(m.seq) <= frontier,
      );
      for (const root of roots.slice(0, 3))
        await h.client.loadThread(c, root.id).catch(() => undefined);
      await h.settle();
      // A page that reached the window merged into it (H went down): the window grew, and its
      // count follows the formula below; otherwise nothing a user sees may have changed.
      if (h.client.engine.conversation(c)?.historyFrontier !== frontier) continue;
      expect({ c, unread: h.client.store.conversation(c)?.unread }).toEqual({
        c,
        unread: before.unread,
      });
    }
    none(counterDivergence(h, h.server.truth(h.userId), exempt));

    // Read to the end with nothing newer than the last /sync: the read is a reset point that wins
    // over the /sync base of the same seq (P20 bd), so the badge goes out at once.
    const synced = h.client.reconcile();
    await h.advance(2_000);
    await synced;
    for (const c of conversations) {
      const w = h.client.engine.conversation(c)?.seqWatermark ?? 0n;
      if (!removed.has(c) && w > 0n) h.client.markRead(c, w);
    }
    await h.advance(2_000);
    none(counterDivergence(h, h.server.truth(h.userId), exempt));
  } finally {
    h.dispose();
  }
}
