import { copyConversation } from '../storage/MemoryStorage.js';
import type {
  MessageSpan,
  OutboxEntry,
  Storage,
  StoredActivity,
  StoredConversation,
  StoredMessage,
  StoredMessageLocal,
  StoredOperation,
  WriteBatch,
} from '../storage/Storage.js';

/**
 * The working set of one write of the sync engine: drafts of the conversations it changes, the
 * messages and message-local records it read and wrote, the outbox and operation changes, the
 * Activity items it added. {@link Transaction.toBatch} turns it into the single atomic
 * {@link WriteBatch}; the engine's committed mirrors are updated only after that write resolved.
 */
export class Transaction {
  readonly drafts = new Map<string, StoredConversation>();
  readonly deleted = new Set<string>();
  readonly dirtyMessages = new Map<string, StoredMessage>();
  readonly dirtyLocals = new Map<string, StoredMessageLocal>();
  readonly outboxPut = new Map<string, OutboxEntry>();
  readonly outboxDelete = new Set<string>();
  readonly operationPut = new Map<string, StoredOperation>();
  readonly operationDelete = new Set<string>();
  readonly activityPut: StoredActivity[] = [];
  readonly spanDelete: MessageSpan[] = [];
  /** Conversations whose message set or any message view (locals, layer) changed. */
  readonly messagesChanged = new Set<string>();
  /** Conversations whose hole check should not wait for the grace period (sync-detected). */
  readonly fillNow = new Set<string>();
  /** A page the client read itself: no news of a hole for a fill that runs. */
  page = false;
  /** A `/sync` is needed (unknown conversation, own membership change). */
  needSync = false;
  /** `GET /api/v1/teams` is needed (an unknown team id in a `/sync` row). */
  needTeams = false;
  /** This write drops what was held of an older line of history (`lineage`, watermark rule 6). */
  restored = false;
  /**
   * Messages stored for the first time in this write, with the conversation state at that moment:
   * the engine decides their Activity items before the write (docs/m3-plan.md P19 h).
   */
  readonly firstStored: { message: StoredMessage; lastReadSeq: bigint }[] = [];
  /**
   * Read cursor moves made by this device's own send (an own root it sent): `(from, to]` was
   * passed, as by a read report; the engine marks the undrawn replies there (P20 (hd) (a)).
   */
  readonly passed: { conversationId: string; from: bigint; to: bigint }[] = [];
  private readonly cache = new Map<string, StoredMessage | undefined>();
  private readonly localCache = new Map<string, StoredMessageLocal | undefined>();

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
    for (const [messageId, local] of this.dirtyLocals) {
      if (local.conversationId === id) this.dirtyLocals.delete(messageId);
    }
    for (const [messageId, local] of this.localCache) {
      if (local?.conversationId === id) this.localCache.set(messageId, undefined);
    }
    for (let i = this.activityPut.length - 1; i >= 0; i -= 1) {
      if (this.activityPut[i]?.conversationId === id) this.activityPut.splice(i, 1);
    }
    for (let i = this.firstStored.length - 1; i >= 0; i -= 1) {
      if (this.firstStored[i]?.message.conversationId === id) this.firstStored.splice(i, 1);
    }
  }

  /** Load messages and their local records into the cache; ids already cached are not read again. */
  async load(ids: Iterable<string>): Promise<void> {
    const unique = [...new Set(ids)];
    const missing = unique.filter((id) => !this.cache.has(id));
    const missingLocals = unique.filter((id) => !this.localCache.has(id));
    const [rows, locals] = await Promise.all([
      missing.length === 0 ? Promise.resolve([]) : this.storage.getMessages(missing),
      missingLocals.length === 0
        ? Promise.resolve([])
        : this.storage.getMessageLocals(missingLocals),
    ]);
    missing.forEach((id, index) => {
      const row = rows[index];
      this.cache.set(
        id,
        row !== undefined && this.deleted.has(row.conversationId) ? undefined : row,
      );
    });
    missingLocals.forEach((id, index) => {
      const row = locals[index];
      this.localCache.set(
        id,
        row !== undefined && this.deleted.has(row.conversationId) ? undefined : row,
      );
    });
  }

  /** A loaded message (see {@link Transaction.load}). */
  message(id: string): StoredMessage | undefined {
    return this.cache.get(id);
  }

  /** A loaded message-local record (see {@link Transaction.load}). */
  local(id: string): StoredMessageLocal | undefined {
    return this.localCache.get(id);
  }

  putMessage(message: StoredMessage): void {
    this.cache.set(message.id, message);
    this.dirtyMessages.set(message.id, message);
    this.messagesChanged.add(message.conversationId);
  }

  putLocal(local: StoredMessageLocal): void {
    this.localCache.set(local.id, local);
    this.dirtyLocals.set(local.id, local);
    this.messagesChanged.add(local.conversationId);
  }

  putOutbox(entry: OutboxEntry): void {
    this.outboxDelete.delete(entry.clientMsgId);
    this.outboxPut.set(entry.clientMsgId, entry);
    this.messagesChanged.add(entry.conversationId);
  }

  deleteOutbox(clientMsgId: string): void {
    this.outboxPut.delete(clientMsgId);
    this.outboxDelete.add(clientMsgId);
  }

  putOperation(operation: StoredOperation): void {
    this.operationDelete.delete(operation.opId);
    this.operationPut.set(operation.opId, operation);
    this.messagesChanged.add(operation.conversationId);
  }

  deleteOperation(operation: StoredOperation): void {
    this.operationPut.delete(operation.opId);
    this.operationDelete.add(operation.opId);
    this.messagesChanged.add(operation.conversationId);
  }

  putActivity(item: StoredActivity): void {
    this.activityPut.push(item);
  }

  deleteSpan(span: MessageSpan): void {
    this.spanDelete.push(span);
    this.messagesChanged.add(span.conversationId);
    for (const [messageId, message] of this.dirtyMessages) {
      if (
        message.conversationId === span.conversationId &&
        message.seq >= span.from &&
        message.seq <= span.to
      ) {
        this.dirtyMessages.delete(messageId);
        this.cache.set(messageId, undefined);
      }
    }
    for (const [messageId, message] of this.cache) {
      if (
        message?.conversationId === span.conversationId &&
        message.seq >= span.from &&
        message.seq <= span.to
      ) {
        this.cache.set(messageId, undefined);
      }
    }
  }

  get empty(): boolean {
    return (
      this.drafts.size === 0 &&
      this.deleted.size === 0 &&
      this.dirtyMessages.size === 0 &&
      this.dirtyLocals.size === 0 &&
      this.outboxPut.size === 0 &&
      this.outboxDelete.size === 0 &&
      this.operationPut.size === 0 &&
      this.operationDelete.size === 0 &&
      this.activityPut.length === 0 &&
      this.spanDelete.length === 0
    );
  }

  toBatch(): WriteBatch {
    const batch: WriteBatch = {};
    if (this.deleted.size > 0) batch.deleteConversations = [...this.deleted];
    if (this.spanDelete.length > 0) batch.deleteMessageSpans = [...this.spanDelete];
    if (this.drafts.size > 0) batch.putConversations = [...this.drafts.values()];
    if (this.dirtyMessages.size > 0) batch.putMessages = [...this.dirtyMessages.values()];
    if (this.dirtyLocals.size > 0) batch.putMessageLocals = [...this.dirtyLocals.values()];
    if (this.outboxDelete.size > 0) batch.deleteOutbox = [...this.outboxDelete];
    if (this.outboxPut.size > 0) batch.putOutbox = [...this.outboxPut.values()];
    if (this.operationDelete.size > 0) batch.deleteOperations = [...this.operationDelete];
    if (this.operationPut.size > 0) batch.putOperations = [...this.operationPut.values()];
    if (this.activityPut.length > 0) batch.putActivity = [...this.activityPut];
    return batch;
  }
}
