import type {
  MessageMentions,
  MyReactionFact,
  ReactionGroup,
  StoredMessage,
  StoredMessageLocal,
  ThreadSummary,
} from '../storage/Storage.js';

/**
 * The M3 merge rules of the client that do not depend on the engine's queue (docs/protocol.md
 * "Mesaj nesnesinin M3 alanları", "Thread (T1)", "Benim tepkim"). Pure functions: the engine's
 * single write path calls them and writes what they return.
 */

/**
 * The emoji of a "my reaction" fact that stands for every emoji no other fact of the same `rev`
 * names: a source that gives the caller's complete set (`OwnReactionsUpdated`, a page's
 * `myReactions`) says "no" for every emoji it does not list. Stored as one fact
 * `{emoji: '*', reacted: false, rev}`; `*` is no standard emoji, so it never collides.
 */
export const ANY_EMOJI = '*';

function sameMentions(a: MessageMentions | undefined, b: MessageMentions | undefined): boolean {
  if (a === undefined || b === undefined) return a === b;
  return (
    a.everyone === b.everyone &&
    a.userIds.length === b.userIds.length &&
    a.userIds.every((id, i) => id === b.userIds[i])
  );
}

function sameReactions(
  a: readonly ReactionGroup[] | undefined,
  b: readonly ReactionGroup[] | undefined,
): boolean {
  const x = a ?? [];
  const y = b ?? [];
  return (
    x.length === y.length &&
    x.every((g, i) => {
      const h = y[i];
      return (
        h?.emoji === g.emoji &&
        g.count === h.count &&
        g.userIds.length === h.userIds.length &&
        g.userIds.every((id, j) => id === h.userIds[j])
      );
    })
  );
}

/** Whether two stored states are the same, every `rev`-state field included (M3, M4 fields too). */
export function sameMessage(a: StoredMessage, b: StoredMessage): boolean {
  return (
    a.id === b.id &&
    a.conversationId === b.conversationId &&
    a.seq === b.seq &&
    a.rev === b.rev &&
    a.senderId === b.senderId &&
    a.clientMsgId === b.clientMsgId &&
    a.body === b.body &&
    a.metadata === b.metadata &&
    a.createdAt === b.createdAt &&
    a.deletedAt === b.deletedAt &&
    a.parentId === b.parentId &&
    a.kind === b.kind &&
    a.editedAt === b.editedAt &&
    a.deletedByModerator === b.deletedByModerator &&
    sameMentions(a.mentions, b.mentions) &&
    sameReactions(a.reactions, b.reactions) &&
    // M4 attachments and the M5 call card hold no bigint; a key order that differs only costs a
    // redundant write.
    JSON.stringify([a.attachments, a.call]) === JSON.stringify([b.attachments, b.call])
  );
}

/** The stored form of a message record: the `thread` summary is never part of it. */
export function storedForm(message: StoredMessage & { thread?: ThreadSummary }): StoredMessage {
  if (message.thread === undefined) return message;
  const copy: StoredMessage & { thread?: ThreadSummary } = { ...message };
  delete copy.thread;
  return copy;
}

/**
 * "Thread (T1)" client rule 1: `incoming` replaces the base only when its `lastReplySeq` is
 * higher (or there is no base). Returns the new local record, or `undefined` when nothing changes.
 */
export function mergeThreadBase(
  local: StoredMessageLocal | undefined,
  id: string,
  conversationId: string,
  incoming: ThreadSummary,
): StoredMessageLocal | undefined {
  const base = local?.threadBase;
  if (base !== undefined && incoming.lastReplySeq <= base.lastReplySeq) return undefined;
  const next: StoredMessageLocal = { ...(local ?? { id, conversationId }) };
  next.threadBase = { ...incoming };
  return next;
}

export interface Fact {
  reacted: boolean;
  rev: bigint;
}

/**
 * What a state's reaction summary says about `emoji` for `userId` ("Benim tepkim" source 1), at
 * the state's `rev`: an emoji not in the summary is not reacted; a complete entry decides; an
 * incomplete entry that lists the user says reacted; an incomplete entry without the user says
 * nothing (`undefined`).
 */
export function summaryFact(state: StoredMessage, userId: string, emoji: string): Fact | undefined {
  const entry = state.reactions?.find((group) => group.emoji === emoji);
  if (entry === undefined) return { reacted: false, rev: state.rev };
  if (entry.userIds.includes(userId)) return { reacted: true, rev: state.rev };
  if (entry.userIds.length === entry.count) return { reacted: false, rev: state.rev };
  return undefined;
}

/** The best stored fact for `emoji`: its own, or the `*` fact when that one is newer. */
export function storedFact(
  facts: readonly MyReactionFact[] | undefined,
  emoji: string,
): Fact | undefined {
  let own: MyReactionFact | undefined;
  let any: MyReactionFact | undefined;
  for (const fact of facts ?? []) {
    if (fact.emoji === emoji) own = fact;
    else if (fact.emoji === ANY_EMOJI) any = fact;
  }
  if (own !== undefined && (any === undefined || own.rev >= any.rev)) return own;
  return any;
}

/** The higher-`rev` of two facts (equal `rev`: they agree; the first is kept). */
export function newer(a: Fact | undefined, b: Fact | undefined): Fact | undefined {
  if (a === undefined) return b;
  if (b === undefined) return a;
  return b.rev > a.rev ? b : a;
}

/**
 * Merge facts into a local record by "the highest `rev` wins per emoji". `complete` facts carry
 * the caller's whole set at one `rev` (a hint, a page envelope): the listed emojis are reacted and
 * a `*` fact says no for every other one. Returns the new record or `undefined` when unchanged.
 */
export function mergeFacts(
  local: StoredMessageLocal | undefined,
  id: string,
  conversationId: string,
  incoming: readonly MyReactionFact[],
): StoredMessageLocal | undefined {
  const facts = [...(local?.myReactions ?? [])];
  let changed = false;
  for (const fact of incoming) {
    if (fact.emoji === ANY_EMOJI) {
      const current = facts.find((f) => f.emoji === ANY_EMOJI);
      if (current !== undefined && current.rev >= fact.rev) continue;
      // Every older fact loses to it; drop them (a fact of the same source keeps its rev).
      for (let i = facts.length - 1; i >= 0; i -= 1) {
        const f = facts[i];
        if (f !== undefined && f.rev < fact.rev) facts.splice(i, 1);
      }
      facts.push({ ...fact });
      changed = true;
      continue;
    }
    const index = facts.findIndex((f) => f.emoji === fact.emoji);
    const own = facts[index];
    if (own !== undefined && own.rev >= fact.rev) continue;
    // Older than a complete set: it loses to the `*` fact (equal rev: the same source, kept).
    const any = facts.find((f) => f.emoji === ANY_EMOJI);
    if (any !== undefined && any.rev > fact.rev) continue;
    if (index >= 0) facts.splice(index, 1);
    facts.push({ ...fact });
    changed = true;
  }
  if (!changed) return undefined;
  return { ...(local ?? { id, conversationId }), myReactions: facts };
}

/** Facts of a complete set (`OwnReactionsUpdated`, a page's `myReactions`) at `rev`. */
export function completeSetFacts(emojis: readonly string[], rev: bigint): MyReactionFact[] {
  return [
    { emoji: ANY_EMOJI, reacted: false, rev },
    ...emojis.map((emoji) => ({ emoji, reacted: true, rev })),
  ];
}

/**
 * The facts a state's summary contributes that the current stored state may stop saying (an
 * entry of `current` that is incomplete and does not list the user): kept as facts so a later
 * state that says nothing about the emoji does not erase older knowledge ("Bir bilgi, daha yüksek
 * rev'li bir bilgi gelene kadar geçerli kalır").
 */
export function silentFacts(
  current: StoredMessage,
  sources: readonly StoredMessage[],
  userId: string,
): MyReactionFact[] {
  const facts: MyReactionFact[] = [];
  for (const entry of current.reactions ?? []) {
    if (entry.userIds.length === entry.count || entry.userIds.includes(userId)) continue;
    let best: Fact | undefined;
    for (const source of sources) best = newer(best, summaryFact(source, userId, entry.emoji));
    if (best !== undefined)
      facts.push({ emoji: entry.emoji, reacted: best.reacted, rev: best.rev });
  }
  return facts;
}

/**
 * The caller's "my reaction" for `emoji` (docs/protocol.md "Benim tepkim"): the highest-`rev`
 * of the stored state's summary and the stored facts; `unknown` when none says anything.
 */
export function myReaction(
  stored: StoredMessage | undefined,
  local: StoredMessageLocal | undefined,
  userId: string,
  emoji: string,
): 'yes' | 'no' | 'unknown' {
  const fact = newer(
    stored === undefined ? undefined : summaryFact(stored, userId, emoji),
    storedFact(local?.myReactions, emoji),
  );
  if (fact === undefined) return 'unknown';
  return fact.reacted ? 'yes' : 'no';
}

/** Insert `seq` into an ascending list without duplicates. */
export function insertSeq(list: readonly bigint[] | undefined, seq: bigint): bigint[] {
  const out = [...(list ?? [])];
  let i = out.length;
  while (i > 0 && (out[i - 1] ?? 0n) > seq) i -= 1;
  if (out[i - 1] !== seq) out.splice(i, 0, seq);
  return out;
}
