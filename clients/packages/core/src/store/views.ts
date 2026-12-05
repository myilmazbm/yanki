import type { OperationKind } from '../outbox/operations.js';
import type {
  MessageMentions,
  OutboxEntry,
  ReactionGroup,
  StoredConversation,
  StoredMessage,
  StoredMessageLocal,
  StoredOperation,
  ThreadSummary,
} from '../storage/Storage.js';
import type { SyncEngine } from '../sync/engine.js';
import { ANY_EMOJI, myReaction, newer, storedFact, summaryFact } from '../sync/rules.js';
import type { MessageView, MyReactionState } from './store.js';

/**
 * The message views (docs/protocol.md "İstemci görünümünün sözlüğü"): the stored state, the
 * derived thread summary ("Thread (T1)" rule 3), "my reaction" and the pending layer of the
 * operation queue ("İşlem kuyruğu (T14)" rule 7). Read only; nothing here writes.
 */

/** What a view of one message is built from. */
export interface ViewSource {
  conversationId: string;
  stored?: StoredMessage;
  /** The outbox entry of a send not acknowledged yet (or failed). */
  entry?: OutboxEntry;
  local?: StoredMessageLocal;
  /** The operations on this message, queue order. */
  operations: readonly StoredOperation[];
  thread?: ThreadSummary;
  threadStale?: boolean;
}

/**
 * An operation whose effect is not in the stored state yet: queued, or acknowledged awaiting it.
 * A failed operation leaves the queue in the write that records the failure (T14 rule 5); a
 * `failed` one a store written before that change may still hold is not a layer.
 */
function layered(op: StoredOperation): boolean {
  return op.state === 'pending' || op.state === 'acked';
}

export function buildMessageView(source: ViewSource, userId: string): MessageView {
  const { stored, entry, local } = source;
  const live = source.operations.filter(layered);
  let displayBody = stored?.body ?? entry?.body ?? '';
  let displayMentions: MessageMentions | undefined = stored?.mentions ?? entry?.mentions;
  for (const op of live) {
    if (op.kind !== 'edit') continue;
    displayBody = op.body ?? '';
    displayMentions = op.mentions;
  }
  // The reaction layer starts from what the stored state says (facts up to its rev).
  const reactions: ReactionGroup[] = (stored?.reactions ?? []).map((g) => ({
    ...g,
    userIds: [...g.userIds],
  }));
  const mine = (emoji: string): boolean | undefined => {
    if (stored === undefined) return undefined;
    const facts = local?.myReactions?.filter((f) => f.rev <= stored.rev);
    return newer(summaryFact(stored, userId, emoji), storedFact(facts, emoji))?.reacted;
  };
  const layerMine = new Map<string, boolean | undefined>();
  for (const op of live) {
    if (op.emoji === undefined || (op.kind !== 'addReaction' && op.kind !== 'removeReaction'))
      continue;
    const emoji = op.emoji;
    const before = layerMine.has(emoji) ? layerMine.get(emoji) : mine(emoji);
    let group = reactions.find((g) => g.emoji === emoji);
    if (op.kind === 'addReaction' && before !== true) {
      if (group === undefined) {
        group = { emoji, count: 0, userIds: [] };
        reactions.push(group);
      }
      group.count += 1;
      if (!group.userIds.includes(userId)) group.userIds.push(userId);
      layerMine.set(emoji, true);
    } else if (op.kind === 'removeReaction' && before === true && group !== undefined) {
      group.count -= 1;
      group.userIds = group.userIds.filter((id) => id !== userId);
      if (group.count <= 0) reactions.splice(reactions.indexOf(group), 1);
      layerMine.set(emoji, false);
    }
  }
  const emojis = new Set<string>(reactions.map((g) => g.emoji));
  for (const op of live) if (op.emoji !== undefined) emojis.add(op.emoji);
  for (const fact of local?.myReactions ?? []) if (fact.emoji !== ANY_EMOJI) emojis.add(fact.emoji);
  for (const g of stored?.reactions ?? []) emojis.add(g.emoji);
  const myReactions = new Map<string, MyReactionState>();
  for (const emoji of emojis) myReactions.set(emoji, myReaction(stored, local, userId, emoji));

  const pending: OperationKind[] = [];
  if (entry?.state === 'pending') pending.push('send');
  for (const op of live) pending.push(op.kind);

  const view: MessageView = {
    conversationId: source.conversationId,
    clientMsgId: stored?.clientMsgId ?? entry?.clientMsgId ?? '',
    displayBody,
    displayReactions: reactions,
    myReactions,
    pending,
    failed: entry?.state === 'failed',
  };
  if (stored !== undefined) {
    view.id = stored.id;
    view.seq = stored.seq;
    view.stored = stored;
  }
  if (displayMentions !== undefined) view.displayMentions = displayMentions;
  const attachments = stored === undefined ? entry?.attachments : stored.attachments;
  if (attachments !== undefined) view.attachments = attachments;
  if (source.thread !== undefined) view.thread = source.thread;
  if (source.threadStale === true) view.threadStale = true;
  return view;
}

/**
 * "Thread (T1)" client rule 3: the shown summary of root `root`, from its base and the replies
 * held here. `b = max(base.lastReplySeq, seq(root))`; with `b ≥ H` the held replies with
 * `b < seq ≤ W` are added; with `b < H` only the base is shown (stale: read the root or the
 * thread page when the thread is shown). No base: nothing is shown.
 */
export async function derivedThread(
  engine: SyncEngine,
  c: StoredConversation | undefined,
  root: StoredMessage,
  base: ThreadSummary | undefined,
): Promise<{ thread?: ThreadSummary; stale?: boolean }> {
  const plan = threadPlan(c, root, base);
  if (plan.kind === 'done') return plan.result;
  if (c === undefined) return { thread: plan.base };
  const replies = (
    await engine.listThread(c.id, root.id, { afterSeq: plan.after, limit: 1_000_000 })
  ).filter((m) => m.seq <= c.seqWatermark);
  return withReplies(plan.base, replies);
}

/**
 * What rule 3 needs for one root: a result without reading (`done`), or the held replies above
 * `after` up to `W` (`read`).
 */
type ThreadPlan =
  | { kind: 'done'; result: { thread?: ThreadSummary; stale?: boolean } }
  | { kind: 'read'; base: ThreadSummary; after: bigint };

function threadPlan(
  c: StoredConversation | undefined,
  root: StoredMessage,
  base: ThreadSummary | undefined,
): ThreadPlan {
  if (base === undefined || root.parentId !== undefined) return { kind: 'done', result: {} };
  if (c === undefined) return { kind: 'done', result: { thread: base } };
  const b = base.lastReplySeq > root.seq ? base.lastReplySeq : root.seq;
  if (b < c.historyFrontier) return { kind: 'done', result: { thread: base, stale: true } };
  if (c.seqWatermark <= b) return { kind: 'done', result: { thread: base } };
  return { kind: 'read', base, after: b };
}

function withReplies(
  base: ThreadSummary,
  replies: readonly StoredMessage[],
): { thread?: ThreadSummary; stale?: boolean } {
  const last = replies.at(-1);
  if (last === undefined) return { thread: base };
  return {
    thread: {
      replyCount: base.replyCount + replies.length,
      lastReplySeq: last.seq,
      lastReplyAt: last.createdAt,
    },
  };
}

/** A view rebuild reads the replies of all its roots in one range read up to this many seqs. */
const SHARED_REPLY_RANGE = 5_000n;

/**
 * {@link derivedThread} for several roots of one conversation, keyed by root id. The replies all
 * of them need are read in ONE range read of `(min after, W]` when that range is at most
 * {@link SHARED_REPLY_RANGE} seqs (a view near the live end); otherwise one read per root.
 */
export async function derivedThreads(
  engine: SyncEngine,
  c: StoredConversation | undefined,
  roots: readonly { root: StoredMessage; base: ThreadSummary | undefined }[],
): Promise<Map<string, { thread?: ThreadSummary; stale?: boolean }>> {
  const out = new Map<string, { thread?: ThreadSummary; stale?: boolean }>();
  const reads = new Map<string, Extract<ThreadPlan, { kind: 'read' }>>();
  let low: bigint | undefined;
  for (const { root, base } of roots) {
    const plan = threadPlan(c, root, base);
    if (plan.kind === 'done') {
      out.set(root.id, plan.result);
    } else {
      reads.set(root.id, plan);
      if (low === undefined || plan.after < low) low = plan.after;
    }
  }
  if (reads.size === 0 || c === undefined || low === undefined) return out;
  const W = c.seqWatermark;
  if (W - low > SHARED_REPLY_RANGE || reads.size === 1) {
    for (const { root, base } of roots) {
      if (reads.has(root.id)) out.set(root.id, await derivedThread(engine, c, root, base));
    }
    return out;
  }
  const byRoot = new Map<string, StoredMessage[]>();
  const held = await engine.listMessages(c.id, { afterSeq: low, limit: Number(W - low) });
  for (const m of held) {
    if (m.seq > W || m.parentId === undefined) continue;
    const plan = reads.get(m.parentId);
    if (plan === undefined || m.seq <= plan.after) continue;
    const list = byRoot.get(m.parentId);
    if (list === undefined) byRoot.set(m.parentId, [m]);
    else list.push(m);
  }
  for (const [id, plan] of reads) out.set(id, withReplies(plan.base, byRoot.get(id) ?? []));
  return out;
}

/**
 * The views of stored messages of one conversation (with their locals, operations and thread
 * summaries), in the order given.
 */
export async function viewsOf(
  engine: SyncEngine,
  conversationId: string,
  messages: readonly StoredMessage[],
  entries: readonly OutboxEntry[],
  userId: string,
): Promise<MessageView[]> {
  if (messages.length === 0) return [];
  const locals = await engine.getMessageLocals(messages.map((m) => m.id));
  const c = engine.conversation(conversationId);
  const operations = engine.operations().filter((op) => op.conversationId === conversationId);
  const threads = await derivedThreads(
    engine,
    c,
    messages.map((root, index) => ({ root, base: locals[index]?.threadBase })),
  );
  const views: MessageView[] = [];
  for (const [index, stored] of messages.entries()) {
    const local = locals[index];
    const { thread, stale } = threads.get(stored.id) ?? {};
    const source: ViewSource = {
      conversationId,
      stored,
      operations: operations.filter(
        (op) => op.messageId === stored.id || op.clientMsgId === stored.clientMsgId,
      ),
    };
    const entry = entries.find((e) => e.clientMsgId === stored.clientMsgId);
    if (entry !== undefined) source.entry = entry;
    if (local !== undefined) source.local = local;
    if (thread !== undefined) source.thread = thread;
    if (stale === true) source.threadStale = true;
    views.push(buildMessageView(source, userId));
  }
  return views;
}
