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
}

/** How far back a burst of new messages is read to find the one to show. */
const READ_BACK = 20;

/**
 * Decides which new messages deserve a browser notification. It watches each conversation's
 * `lastSeq` in the store; when it grows, it reads the newest messages this device holds above
 * what it had seen (and above the read cursor) and shows at most one notification for the
 * conversation: the newest message that
 * - someone else sent (never one's own, from this or another device),
 * - is not deleted and is a message of the main timeline, or a reply that mentions the user,
 * - passes the conversation's settings: never when muted, never at level `none`, at level
 *   `mentions` only when it mentions the user or everyone (T6; the counters do not change),
 * and only while the user is not reading that conversation. The first state it sees is the
 * starting point: what the device catches up on at sign-in is not announced.
 */
export class MessageNotifier {
  private seen: Map<string, bigint> | null = null;

  constructor(private readonly deps: NotifierDeps) {}

  update(conversations: readonly ConversationView[]): void {
    if (this.seen === null) {
      this.seen = new Map(conversations.map((view) => [view.id, view.lastSeq]));
      return;
    }
    const present = new Set<string>();
    for (const view of conversations) {
      present.add(view.id);
      // A conversation that appears now (someone started one with the user) starts from zero.
      const before = this.seen.get(view.id) ?? 0n;
      if (view.lastSeq <= before) continue;
      this.seen.set(view.id, view.lastSeq);
      if (this.wanted(view)) void this.consider(view, before);
    }
    for (const id of [...this.seen.keys()]) if (!present.has(id)) this.seen.delete(id);
  }

  private wanted(view: ConversationView): boolean {
    if (!this.deps.allowed()) return false;
    if (view.muted === true || view.notifyLevel === 'none') return false;
    return !this.deps.viewing(view.id);
  }

  private async consider(view: ConversationView, before: bigint): Promise<void> {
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
      const mentionsMe =
        self !== null &&
        (message.mentions?.userIds.includes(self) === true || message.mentions?.everyone === true);
      if (message.parentId !== undefined && !mentionsMe) continue;
      if (onlyMentions && !mentionsMe) continue;
      // The user may have opened it or turned notifications off while the read ran.
      if (this.wanted(view)) this.deps.show(view, message);
      return;
    }
  }
}
