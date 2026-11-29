import { copyConversation } from '../storage/MemoryStorage.js';
import type {
  OutboxEntry,
  Storage,
  StoredConversation,
  StoredMessage,
  WriteBatch,
} from '../storage/Storage.js';

/**
 * The working set of one write of the sync engine: drafts of the conversations it changes, the
 * messages it read and wrote, the outbox changes. {@link Transaction.toBatch} turns it into the
 * single atomic {@link WriteBatch}; the engine's committed mirror is updated only after that
 * write resolved.
 */
export class Transaction {
  readonly drafts = new Map<string, StoredConversation>();
  readonly deleted = new Set<string>();
  readonly dirtyMessages = new Map<string, StoredMessage>();
  readonly outboxPut = new Map<string, OutboxEntry>();
  readonly outboxDelete = new Set<string>();
  /** Conversations whose message set changed. */
  readonly messagesChanged = new Set<string>();
  /** Conversations whose hole check should not wait for the grace period (sync-detected). */
  readonly fillNow = new Set<string>();
  /** A `/sync` is needed (unknown conversation, own membership change). */
  needSync = false;
  private readonly cache = new Map<string, StoredMessage | undefined>();

  constructor(
    private readonly storage: Storage,
    private readonly mirror: ReadonlyMap<string, StoredConversation>,
  ) {}

  /** The current state of a conversation in this transaction, or `undefined`. Read only. */
  peek(id: string): StoredConversation | undefined {
    const draft = this.drafts.get(id);
    if (draft !== undefined) return draft;
    if (this.deleted.has(id)) return undefined;
    return this.mirror.get(id);
  }

  /** A writable draft of an existing conversation, or `undefined`. */
  edit(id: string): StoredConversation | undefined {
    const draft = this.drafts.get(id);
    if (draft !== undefined) return draft;
    if (this.deleted.has(id)) return undefined;
    const committed = this.mirror.get(id);
    if (committed === undefined) return undefined;
    const copy = copyConversation(committed);
    this.drafts.set(id, copy);
    return copy;
  }

  /** Insert or replace a conversation. */
  put(conversation: StoredConversation): StoredConversation {
    this.drafts.set(conversation.id, conversation);
    return conversation;
  }

  /** A conversation no `/sync` has listed yet: it records what is applied, claims nothing. */
  createStub(id: string): StoredConversation {
    this.needSync = true;
    return this.put({
      id,
      synced: false,
      lastSeq: 0n,
      lastRev: 0n,
      lastReadSeq: 0n,
      visibleFromSeq: 1n,
      membersRev: 0n,
      historyFrontier: 0n,
      seqWatermark: 0n,
      revWatermark: 0n,
      seqApplied: [],
      revApplied: [],
      membersStale: false,
    });
  }

  /** Remove a conversation and its messages (also the ones written earlier in this transaction). */
  deleteConversation(id: string): void {
    this.deleted.add(id);
    this.drafts.delete(id);
    this.messagesChanged.add(id);
    for (const [messageId, message] of this.dirtyMessages) {
      if (message.conversationId === id) this.dirtyMessages.delete(messageId);
    }
    for (const [messageId, message] of this.cache) {
      if (message?.conversationId === id) this.cache.set(messageId, undefined);
    }
  }

  /** Load messages into the cache; ids already cached are not read again. */
  async load(ids: Iterable<string>): Promise<void> {
    const missing = [...new Set(ids)].filter((id) => !this.cache.has(id));
    if (missing.length === 0) return;
    const rows = await this.storage.getMessages(missing);
    missing.forEach((id, index) => {
      const row = rows[index];
      this.cache.set(
        id,
        row !== undefined && this.deleted.has(row.conversationId) ? undefined : row,
      );
    });
  }

  /** A loaded message (see {@link Transaction.load}). */
  message(id: string): StoredMessage | undefined {
    return this.cache.get(id);
  }

  putMessage(message: StoredMessage): void {
    this.cache.set(message.id, message);
    this.dirtyMessages.set(message.id, message);
    this.messagesChanged.add(message.conversationId);
  }

  putOutbox(entry: OutboxEntry): void {
    this.outboxDelete.delete(entry.clientMsgId);
    this.outboxPut.set(entry.clientMsgId, entry);
  }

  deleteOutbox(clientMsgId: string): void {
    this.outboxPut.delete(clientMsgId);
    this.outboxDelete.add(clientMsgId);
  }

  get empty(): boolean {
    return (
      this.drafts.size === 0 &&
      this.deleted.size === 0 &&
      this.dirtyMessages.size === 0 &&
      this.outboxPut.size === 0 &&
      this.outboxDelete.size === 0
    );
  }

  toBatch(): WriteBatch {
    const batch: WriteBatch = {};
    if (this.deleted.size > 0) batch.deleteConversations = [...this.deleted];
    if (this.drafts.size > 0) batch.putConversations = [...this.drafts.values()];
    if (this.dirtyMessages.size > 0) batch.putMessages = [...this.dirtyMessages.values()];
    if (this.outboxDelete.size > 0) batch.deleteOutbox = [...this.outboxDelete];
    if (this.outboxPut.size > 0) batch.putOutbox = [...this.outboxPut.values()];
    return batch;
  }
}
