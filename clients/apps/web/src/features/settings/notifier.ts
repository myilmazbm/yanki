import type { ConversationView, MessageQuery, StoredMessage } from '@yanki/core';

/** What the notifier needs from the app; each is a plain function so the rule is testable. */
export interface NotifierDeps {
  readonly listMessages: (conversationId: string, query: MessageQuery) => Promise<StoredMessage[]>;
  readonly selfId: () => string | null;
  /** The user turned notifications on and the browser allows them. */
  readonly allowed: () => boolean;
  /** The user is reading this conversation now (open, and the page visible and focused). */
  readonly viewing: (conversationId: string) => boolean;
  readonly show: (view: ConversationView, message: StoredMessage) => void;
  /** Runs `run` after `ms`; returns the cancel. Default `setTimeout`. */
  readonly setTimer?: (run: () => void, ms: number) => () => void;
  /** How long a conversation no `/sync` has listed yet is waited for. Default 5 s. */
  readonly unknownWaitMs?: number;
  /**
   * Resolves once the sender's name is known (the directory answered), or after `timeoutMs`: the
   * notification is then made without it. Default: made at once.
   */
  readonly nameReady?: (userId: string, timeoutMs: number) => Promise<void>;
  /** The clock of the waits' bound. Default `Date.now`. */
  readonly now?: () => number;
}

/**
 * A conversation the device learnt of from a live message before its `/sync` row (the first
 * message of a new conversation, or a race) is a stub: its kind, title, mute and notify level are
 * not known. The engine asks for its row at once (within the hint's jitter, up to 2 s, P5), so the
 * notification waits for the row this long at most and is then made without it.
 */
const UNKNOWN_WAIT_MS = 5_000;

/**
 * `MessageKind.CALL`, the call card (`CALL_KIND` of `text/callLine.ts`; written again here so this
 * lazy part imports nothing the first load holds, README "İlk yük").
 */
const CALL_KIND = 3;

/** How far back a burst of new messages is read to find the one to show. */
const READ_BACK = 20;

/**
 * Decides which new messages deserve a browser notification. It watches each conversation's
 * `lastSeq` in the store; when it grows, it reads the newest messages this device holds above
 * what it had seen (and above the read cursor) and shows at most one notification for the
 * conversation: the newest message that
 * - someone else sent (never one's own, from this or another device),
 * - is not deleted,
 * - is not a call card (M5: the ring, the missed-call notice and the notice of a
 *   meeting's start already told its people),
 * - passes the conversation's settings: never when muted, never at level `none`, at level
 *   `mentions` only when it mentions the user, or everyone in a direct chat or a group (T6; the
 *   counters do not change); in a channel a call to everyone reaches level `all` only, in a root
 *   message and in a reply alike, as the push table says (docs/protocol.md "Push kuralı (T15 a)"),
 * - is not a channel's reply that mentions neither the user nor everyone (the same table; in a
 *   direct chat or a group a reply is a message like any other, and still not one the unread count
 *   counts). A channel's root message at level `all` is the one difference from the table: it is
 *   announced without a mention, as the menu's words promise, and gets no push,
 * and only while the user is not reading that conversation. The first state it sees is the
 * starting point: what the device catches up on at sign-in is not announced. A conversation the
 * device knows only from a live message (no `/sync` row yet) is waited for, a few seconds at most,
 * so the notification does not guess its kind or ignore its mute.
 */
export class MessageNotifier {
  private seen: Map<string, bigint> | null = null;
  /** The newest view of each conversation, for a wait that ends without its row. */
  private latest = new Map<string, ConversationView>();
  /**
   * Conversations waited for until their `/sync` row arrives: what was seen before, the cancel,
   * and when the wait ends (the sender's name is waited for within the same bound).
   */
  private readonly waiting = new Map<
    string,
    { before: bigint; cancel: () => void; deadline: number }
  >();

  constructor(private readonly deps: NotifierDeps) {}

  update(conversations: readonly ConversationView[]): void {
    this.latest = new Map(conversations.map((view) => [view.id, view]));
    if (this.seen === null) {
      this.seen = new Map(conversations.map((view) => [view.id, view.lastSeq]));
      return;
    }
    const present = new Set<string>();
    for (const view of conversations) {
      present.add(view.id);
      const wait = this.waiting.get(view.id);
      if (wait !== undefined && view.synced) {
        // The row arrived: its kind, names and settings decide now.
        wait.cancel();
        this.waiting.delete(view.id);
        this.seen.set(view.id, view.lastSeq);
        if (this.wanted(view)) void this.consider(view, wait.before, wait.deadline);
        continue;
      }
      // A conversation that appears now (someone started one with the user) starts from zero.
      const before = this.seen.get(view.id) ?? 0n;
      if (view.lastSeq <= before) continue;
      this.seen.set(view.id, view.lastSeq);
      if (wait !== undefined) continue;
      if (!view.synced) {
        this.wait(view.id, before);
        continue;
      }
      if (this.wanted(view)) void this.consider(view, before, this.now() + this.waitMs());
    }
    for (const id of [...this.seen.keys()]) if (!present.has(id)) this.seen.delete(id);
    for (const [id, wait] of [...this.waiting]) {
      if (present.has(id)) continue;
      wait.cancel();
      this.waiting.delete(id);
    }
  }

  /** Stops every wait (the client this notifier watched is gone). */
  dispose(): void {
    for (const wait of this.waiting.values()) wait.cancel();
    this.waiting.clear();
  }

  private wait(id: string, before: bigint): void {
    const setTimer =
      this.deps.setTimer ??
      ((run: () => void, ms: number) => {
        const handle = setTimeout(run, ms);
        return () => {
          clearTimeout(handle);
        };
      });
    const cancel = setTimer(() => {
      if (this.waiting.get(id)?.cancel !== cancel) return;
      this.waiting.delete(id);
      // No row in time: made without it; `describe` words it so it is right for either kind.
      const view = this.latest.get(id);
      if (view !== undefined && this.wanted(view)) void this.consider(view, before, this.now());
    }, this.waitMs());
    this.waiting.set(id, { before, cancel, deadline: this.now() + this.waitMs() });
  }

  private now(): number {
    return (this.deps.now ?? Date.now)();
  }

  private waitMs(): number {
    return this.deps.unknownWaitMs ?? UNKNOWN_WAIT_MS;
  }

  private wanted(view: ConversationView): boolean {
    if (!this.deps.allowed()) return false;
    if (view.muted === true || view.notifyLevel === 'none') return false;
    return !this.deps.viewing(view.id);
  }

  /** `deadline`: the sender's name is waited for until then (the bound of {@link wait}). */
  private async consider(view: ConversationView, before: bigint, deadline: number): Promise<void> {
    const from = view.lastReadSeq > before ? view.lastReadSeq : before;
    let messages: StoredMessage[];
    try {
      messages = await this.deps.listMessages(view.id, {
        beforeSeq: view.lastSeq + 1n,
        limit: READ_BACK,
      });
    } catch {
      return;
    }
    const self = this.deps.selfId();
    const onlyMentions = view.notifyLevel === 'mentions';
    for (let index = messages.length - 1; index >= 0; index--) {
      const message = messages.at(index);
      if (message === undefined || message.seq <= from) break;
      if (message.senderId === self || message.deletedAt !== undefined) continue;
      // The rule's one exception (M5): a call card raises nothing. Who was rung was told by the
      // ring and is told of a missed call by its own notice; a card counts as unread all the same.
      if (message.kind === CALL_KIND) continue;
      const named = self !== null && message.mentions?.userIds.includes(self) === true;
      const everyone = message.mentions?.everyone === true;
      // A kind not known (no row in time) is taken for a channel's: a reply is not announced to
      // someone it may not reach.
      const channel = view.type !== 'dm' && view.type !== 'group';
      if (onlyMentions && !named && (channel || !everyone)) continue;
      if (channel && message.parentId !== undefined && !named && !everyone) continue;
      // The title names the sender: a first message often comes from someone not looked up yet.
      const { nameReady } = this.deps;
      if (nameReady !== undefined) {
        await nameReady(message.senderId, Math.max(0, deadline - this.now())).catch(
          () => undefined,
        );
      }
      // The user may have opened it or turned notifications off while the reads ran.
      if (this.wanted(view)) this.deps.show(view, message);
      return;
    }
  }
}
