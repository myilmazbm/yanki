import { create } from '@bufbuild/protobuf';
import type { Ack, Welcome } from '@yanki/protocol/v1';
import {
  AddReactionSchema,
  DeleteMessageSchema,
  EditMessageSchema,
  ErrorCode,
  MentionsSchema,
  RemoveReactionSchema,
  SendMessageSchema,
} from '@yanki/protocol/v1';
import { isYankiWsError } from '../errors.js';
import { createEmitter } from '../events.js';
import type { EventSubscriber } from '../events.js';
import type { Logger } from '../logger.js';
import type {
  MessageMentions,
  OutboxEntry,
  StoredOperation,
  StoredOperationKind,
} from '../storage/Storage.js';
import type { SyncEngine } from '../sync/engine.js';
import { FEATURE_LEVEL_M3, FEATURE_LEVEL_M4 } from '../sync/featureLevel.js';
import { OneShotTimer } from '../sync/timer.js';
import { isStandardEmoji } from '../text/emoji.js';
import { wellFormed } from '../text/wellFormed.js';
import type { TimerHost } from '../time.js';
import { backoffDelayMs } from '../ws/backoff.js';
import type { ClientFrameBody } from '../ws/codec.js';
import type { WsClient } from '../ws/types.js';
import type { MessageRef, OperationFailure, SendExtras } from './operations.js';
import { isM3Send } from './operations.js';
import type { SendLimits } from './validate.js';
import {
  DEFAULT_MESSAGE_LIMITS,
  validateAttachments,
  validateExtras,
  validateSend,
  YankiSendError,
} from './validate.js';

/**
 * Permanent answers (docs/protocol.md "Gönderim"): the same request gets the same answer, so
 * the entry is marked failed and the next one goes ahead. A code this client does not know is
 * permanent too (P1, "Duyuru ve sürüm uyumu (T8)").
 */
const PERMANENT: ReadonlySet<ErrorCode> = new Set([
  ErrorCode.CONFLICT,
  ErrorCode.LIMIT_EXCEEDED,
  ErrorCode.INVALID_FRAME,
  ErrorCode.NOT_FOUND,
  ErrorCode.FORBIDDEN,
  // M4 (T10): an attachment is not acceptable; the uploader reads why from the upload's state.
  ErrorCode.ATTACHMENT_REJECTED,
]);

const RETRY_BACKOFF = { initialMs: 1_000, maxMs: 30_000, factor: 2, jitter: 0.2 } as const;
const DEFAULT_RATE_LIMIT_RETRY_MS = 1_000;
/** Recent messages searched for a `clientMsgId` whose send is already acknowledged. */
const RESOLVE_SCAN = 500;

/** The limits a queued request is checked against (`ChatState.limits`). */
export interface QueueLimits extends SendLimits {
  maxMentionsPerMessage?: number;
}

export interface OutboxOptions {
  engine: SyncEngine;
  ws: WsClient;
  timers: TimerHost;
  random: () => number;
  logger: Logger;
  /** Generates the `clientMsgId` of a new message and the `opId` of an operation (UUIDv7). */
  newId: () => string;
  /** The limits of the current session (`Welcome.limits`), for local validation. */
  limits: () => QueueLimits;
  /**
   * The effective feature level of the open connection (P19 g). M3 requests wait in the queue while
   * it is below 3 ("İşlem kuyruğu (T14)" rule 6), M4 requests (a send with attachments, an
   * empty-bodied edit) while it is below 4 ("Düzey 4 (T14)"). Default: 0.
   */
  level?: () => number;
}

export interface OutboxEvents extends Record<string, unknown[]> {
  /** The set of entries or operations, or the state of one, changed. */
  changed: [];
  /** A send or an operation failed permanently (rule 5). */
  failed: [failure: OperationFailure];
}

/** The `yanki.v1.ErrorCode` name of a code, or `ERROR_CODE_<n>` for one this client does not know. */
function codeName(code: ErrorCode): string {
  const name = (ErrorCode as unknown as Record<number, string | undefined>)[code];
  return name === undefined ? `ERROR_CODE_${String(code)}` : `ERROR_CODE_${name}`;
}

/**
 * Whether this client knows the code. `UNSPECIFIED` is not a code a server answers with: frames
 * carry enum NAMES (proto3 JSON), and a name this client does not know decodes to 0, so a 0 in an
 * `Error` that answers a request is a newer server's code, permanent like any unknown one (P1).
 */
function isKnownCode(code: ErrorCode): boolean {
  if (code === ErrorCode.UNSPECIFIED) return false;
  return (ErrorCode as unknown as Record<number, string | undefined>)[code] !== undefined;
}

/** The operations that are M3 requests (T8); a delete is not. */
function isM3Operation(kind: StoredOperationKind): boolean {
  return kind !== 'delete';
}

/**
 * The durable operation queue (docs/protocol.md "Outbox kuralları", "İşlem kuyruğu (T14)"): the M2
 * outbox grown to sends, edits, deletes and reactions.
 *
 * - The `clientMsgId` and an operation's `opId` are generated once and stored; every attempt
 *   reuses them. Nothing queued is lost: an entry leaves the store only in the engine's write that
 *   applies the answer.
 * - Sends: per conversation at most ONE in flight; the next waits for the previous one's Ack or
 *   permanent error (rule 1). An entry is marked `transmitted` in a durable write before its frame
 *   is first written to a socket.
 * - Operations: per message one at a time, in order; other messages and the sends do not wait
 *   for them (rule 2). An operation on a send without Ack waits for its id (rule 3); an edit or
 *   delete of a send not transmitted yet rewrites or removes the entry instead.
 * - M3 requests wait while the effective level is below 3 (rule 6); a held reply or mention send
 *   holds the later sends of its conversation (rule 1).
 * - A request the socket client refused because its connection is gone waits for the next
 *   `Welcome`; nothing more is tried on that connection, whatever the client's state says. So the
 *   same entry never goes twice without a timer or a new connection in between.
 * - Transient failures retry with the same id (a rate limit waits `retryAfterMs` at least); a
 *   permanent one (or an unknown code) is reported through `failed`: a send stays as `failed`
 *   (retried or discarded by the user, M2) and the operations on it fall with it, unreported
 *   (rule 4); an edit, delete or reaction leaves the queue in the write that records the failure
 *   (rule 5), so its layer goes and the message shows its stored state again.
 */
export class Outbox implements EventSubscriber<OutboxEvents> {
  private readonly emitter = createEmitter<OutboxEvents>();
  private readonly entries = new Map<string, OutboxEntry>();
  /** `conversationId → clientMsgId` of the send in flight. */
  private readonly inFlight = new Map<string, string>();
  /** `messageId → opId` of the operation in flight. */
  private readonly opInFlight = new Map<string, string>();
  /** Attempts and earliest next attempt, by `clientMsgId` or `opId`. */
  private readonly attempts = new Map<string, number>();
  private readonly notBefore = new Map<string, number>();
  private readonly timer: OneShotTimer;
  private nextOrder = 1;
  private disposed = false;
  /** The `Welcome` of the last connection found gone: nothing is tried on it again. */
  private gone: Welcome | null = null;

  constructor(private readonly options: OutboxOptions) {
    this.timer = new OneShotTimer(options.timers);
    options.engine.on('operations', () => {
      this.emitChanged();
      this.pump();
    });
  }

  on: EventSubscriber<OutboxEvents>['on'] = (event, listener) => this.emitter.on(event, listener);
  once: EventSubscriber<OutboxEvents>['once'] = (event, listener) =>
    this.emitter.once(event, listener);
  off: EventSubscriber<OutboxEvents>['off'] = (event, listener) => {
    this.emitter.off(event, listener);
  };
  listenerCount: EventSubscriber<OutboxEvents>['listenerCount'] = (event) =>
    this.emitter.listenerCount(event);

  /** Resume from the committed outbox and operations (after a restart or a crash). */
  load(entries: readonly OutboxEntry[]): void {
    for (const entry of entries) {
      // An older version stored bodies as typed; a stored edit heals when it is sent.
      this.entries.set(entry.clientMsgId, { ...entry, body: wellFormed(entry.body) });
      if (entry.order >= this.nextOrder) this.nextOrder = entry.order + 1;
    }
    for (const op of this.options.engine.operations()) {
      if (op.order >= this.nextOrder) this.nextOrder = op.order + 1;
    }
    this.emitChanged();
  }

  /** Every entry, send order. */
  list(): OutboxEntry[] {
    return [...this.entries.values()].sort((a, b) => a.order - b.order).map((e) => ({ ...e }));
  }

  /** Every operation of the queue (pending, or acknowledged awaiting its state). */
  operations(): StoredOperation[] {
    return this.options.engine.operations();
  }

  /**
   * The queue holds something signing out would lose: a send (pending, or failed and waiting for
   * the user's retry or discard) or a pending operation. An acknowledged one (`acked`, only its
   * layer waits) does not count, and a failed operation has left the queue (rule 5).
   */
  hasPending(): boolean {
    return (
      this.entries.size > 0 || this.options.engine.operations().some((op) => op.state === 'pending')
    );
  }

  /**
   * Queue a message. Resolves with its `clientMsgId` once the entry is durable; the send itself
   * happens when the connection is open, the conversation's previous send is settled and, for an
   * M3 send, the level is 3.
   *
   * @throws {YankiSendError} when the server would reject the message permanently.
   */
  async send(
    conversationId: string,
    body: string,
    metadata = '',
    extras?: SendExtras,
  ): Promise<string> {
    const limits = this.limits();
    // Before anything is stored: the row, the entry and the server's message are one text.
    body = wellFormed(body);
    metadata = wellFormed(metadata);
    const attachments = extras?.attachments?.map((a) => ({ ...a, id: a.id.toLowerCase() }));
    const files = attachments !== undefined && attachments.length > 0;
    if (files) validateAttachments(attachments.map((a) => a.id));
    validateSend(body, metadata, limits, files);
    const parentId = extras?.parentId?.toLowerCase();
    const mentions = normalizeMentions(extras?.mentions);
    validateExtras(mentions, parentId, limits);
    const entry: OutboxEntry = {
      clientMsgId: this.options.newId(),
      conversationId,
      body,
      metadata,
      createdAt: this.options.timers.now(),
      order: this.takeOrder(),
      state: 'pending',
      transmitted: false,
    };
    if (parentId !== undefined) entry.parentId = parentId;
    if (mentions !== undefined) entry.mentions = mentions;
    if (files) entry.attachments = attachments;
    await this.options.engine.writeOutbox({ put: [entry] });
    this.entries.set(entry.clientMsgId, entry);
    this.emitChanged();
    this.pump();
    return entry.clientMsgId;
  }

  /**
   * Queue an edit of an own message (the full new mention list). Before the send is transmitted
   * it rewrites the entry; afterwards it is an operation of its own (rule 3).
   */
  async edit(
    conversationId: string,
    ref: MessageRef,
    body: string,
    mentions?: MessageMentions,
  ): Promise<void> {
    const limits = this.limits();
    body = wellFormed(body);
    const entry =
      'clientMsgId' in ref ? this.entries.get(ref.clientMsgId.toLowerCase()) : undefined;
    // M4 ("Düzenleme (M4)"): only a file message's caption may be emptied.
    validateSend(
      body,
      '',
      limits,
      body === '' &&
        (entry?.attachments !== undefined ||
          ('messageId' in ref &&
            (await this.options.engine.getMessages([ref.messageId.toLowerCase()]))[0]?.kind === 2)),
    );
    const list = normalizeMentions(mentions);
    validateExtras(list, undefined, limits);
    if (entry !== undefined && (entry.transmitted === false || entry.state === 'failed')) {
      const next: OutboxEntry = { ...entry, body };
      if (list === undefined) delete next.mentions;
      else next.mentions = list;
      // In memory before the write: a transmission that starts meanwhile sends (and marks) this
      // body, and its mark is queued behind this write, so the store never keeps the old body.
      this.entries.set(entry.clientMsgId, next);
      try {
        await this.options.engine.writeOutbox({ put: [next] });
      } catch (error) {
        if (this.entries.get(entry.clientMsgId) === next)
          this.entries.set(entry.clientMsgId, entry);
        throw error;
      }
      this.emitChanged();
      return;
    }
    const op = await this.operation(conversationId, ref, 'edit');
    if (op === null) return;
    op.body = body;
    if (list !== undefined) op.mentions = list;
    await this.queue(op);
  }

  /** Queue a delete. A send not transmitted yet is removed and never sent (rule 3). */
  async remove(conversationId: string, ref: MessageRef): Promise<void> {
    const entry =
      'clientMsgId' in ref ? this.entries.get(ref.clientMsgId.toLowerCase()) : undefined;
    if (entry !== undefined && (entry.transmitted === false || entry.state === 'failed')) {
      await this.discard(entry.clientMsgId);
      return;
    }
    const op = await this.operation(conversationId, ref, 'delete');
    if (op !== null) await this.queue(op);
  }

  /** Queue an own reaction's addition or removal (always an operation of its own). */
  async react(conversationId: string, ref: MessageRef, emoji: string, add: boolean): Promise<void> {
    if (!isStandardEmoji(emoji)) {
      throw new YankiSendError('invalid-emoji', 'not an emoji of the standard set');
    }
    const op = await this.operation(conversationId, ref, add ? 'addReaction' : 'removeReaction');
    if (op === null) return;
    op.emoji = emoji;
    await this.queue(op);
  }

  /** Put a failed entry back into the queue. */
  async retry(clientMsgId: string): Promise<void> {
    const entry = this.entries.get(clientMsgId);
    if (entry?.state !== 'failed') return;
    const next: OutboxEntry = { ...entry, state: 'pending' };
    delete next.error;
    await this.options.engine.writeOutbox({ put: [next] });
    this.entries.set(clientMsgId, next);
    this.attempts.delete(clientMsgId);
    this.notBefore.delete(clientMsgId);
    this.emitChanged();
    this.pump();
  }

  /**
   * Drop an entry (typically a failed one) with the operations that wait for its id. A send
   * already in flight may still be stored.
   */
  async discard(clientMsgId: string): Promise<void> {
    const entry = this.entries.get(clientMsgId);
    if (entry === undefined) return;
    const dependent = this.options.engine
      .operations()
      .filter((op) => op.clientMsgId === clientMsgId);
    // Out of memory before the write: a transmission not started yet never starts, and one whose
    // mark is queued behind this delete finds the entry gone and writes nothing (`markTransmitted`).
    this.entries.delete(clientMsgId);
    try {
      await this.options.engine.writeQueue({
        deleteOutbox: [clientMsgId],
        deleteOperations: dependent,
      });
    } catch (error) {
      if (!this.entries.has(clientMsgId)) this.entries.set(clientMsgId, entry);
      throw error;
    }
    this.forget(clientMsgId);
    this.emitChanged();
  }

  /** The session is open (and the store is this user's): send what is due. */
  handleOpen(): void {
    this.pump();
  }

  /** The engine committed the message of these entries; they are gone from the store. */
  handleResolved(clientMsgIds: readonly string[]): void {
    let changed = false;
    for (const id of clientMsgIds) {
      if (!this.entries.has(id)) continue;
      this.forget(id);
      changed = true;
    }
    if (changed) {
      this.emitChanged();
      this.pump();
    }
  }

  /** The store was cleared (another user). */
  handleReset(): void {
    this.entries.clear();
    this.attempts.clear();
    this.notBefore.clear();
    this.emitChanged();
  }

  dispose(): void {
    this.disposed = true;
    this.timer.clear();
  }

  private limits(): Required<QueueLimits> {
    const limits = this.options.limits();
    return {
      ...limits,
      maxMentionsPerMessage:
        limits.maxMentionsPerMessage ?? DEFAULT_MESSAGE_LIMITS.maxMentionsPerMessage,
    };
  }

  private takeOrder(): number {
    const order = this.nextOrder;
    this.nextOrder += 1;
    return order;
  }

  /**
   * A new operation on `ref`, named by the message id once it is known (rule 3). `null` when `ref`
   * is the `clientMsgId` of an acknowledged send this client cannot find among the recent
   * messages: the operation cannot be sent, so it fails like a refused one, through `failed`
   * with `ERROR_CODE_NOT_FOUND` (the call itself rejects only when nothing could be queued).
   */
  private async operation(
    conversationId: string,
    ref: MessageRef,
    kind: StoredOperationKind,
  ): Promise<StoredOperation | null> {
    const op: StoredOperation = {
      opId: this.options.newId(),
      kind,
      conversationId,
      createdAt: this.options.timers.now(),
      order: 0,
      state: 'pending',
    };
    if ('messageId' in ref) {
      op.messageId = ref.messageId.toLowerCase();
    } else {
      const clientMsgId = ref.clientMsgId.toLowerCase();
      if (this.entries.has(clientMsgId)) {
        op.clientMsgId = clientMsgId;
      } else {
        const messageId = await this.resolve(conversationId, clientMsgId);
        if (messageId === undefined) {
          this.report({ kind, conversationId, clientMsgId, code: codeName(ErrorCode.NOT_FOUND) });
          return null;
        }
        op.messageId = messageId;
      }
    }
    op.order = this.takeOrder();
    return op;
  }

  /** The id of an own message whose send is already acknowledged. */
  private async resolve(conversationId: string, clientMsgId: string): Promise<string | undefined> {
    for (const op of this.options.engine.operations()) {
      if (op.clientMsgId === clientMsgId && op.messageId !== undefined) return op.messageId;
    }
    const recent = await this.options.engine.listMessages(conversationId, { limit: RESOLVE_SCAN });
    return recent.find((m) => m.clientMsgId === clientMsgId)?.id;
  }

  private async queue(op: StoredOperation): Promise<void> {
    await this.options.engine.writeQueue({ putOperations: [op] });
    this.emitChanged();
    this.pump();
  }

  private forget(id: string): void {
    this.entries.delete(id);
    this.attempts.delete(id);
    this.notBefore.delete(id);
  }

  private level(): number {
    return this.options.level?.() ?? 0;
  }

  private pump(): void {
    if (this.disposed) return;
    this.timer.clear();
    const { ws } = this.options;
    if (ws.state !== 'open' || ws.welcome === this.gone) return;
    const now = this.options.timers.now();
    const level = this.level();
    const m3 = level >= FEATURE_LEVEL_M3;
    const m4 = level >= FEATURE_LEVEL_M4;
    let wake = Number.POSITIVE_INFINITY;
    const due = (id: string): boolean => {
      const at = this.notBefore.get(id) ?? 0;
      if (at <= now) return true;
      wake = Math.min(wake, at);
      return false;
    };
    const heads = new Map<string, OutboxEntry>();
    for (const entry of this.list()) {
      if (entry.state !== 'pending' || heads.has(entry.conversationId)) continue;
      heads.set(entry.conversationId, entry);
    }
    for (const [conversationId, head] of heads) {
      if (this.inFlight.has(conversationId)) continue;
      // Rule 6: an M3 (or M4: files) send waits, and the later sends behind it (rule 1).
      if (!m3 && isM3Send(head)) continue;
      if (!m4 && head.attachments !== undefined) continue;
      if (due(head.clientMsgId)) this.fire(head);
    }
    const opHeads = new Map<string, StoredOperation>();
    for (const op of this.options.engine.operations()) {
      const key = op.messageId ?? `c:${op.clientMsgId ?? ''}`;
      if (op.state !== 'pending' || opHeads.has(key)) continue;
      opHeads.set(key, op);
    }
    for (const [key, op] of opHeads) {
      if (op.messageId === undefined || this.opInFlight.has(key)) continue;
      if (!m3 && isM3Operation(op.kind)) continue;
      if (!m4 && op.kind === 'edit' && op.body === '') continue; // M4: an emptied caption
      if (due(op.opId)) this.fireOperation(op, op.messageId);
    }
    if (Number.isFinite(wake)) {
      this.timer.arm(wake - now, () => {
        this.pump();
      });
    }
  }

  private fire(entry: OutboxEntry): void {
    const { clientMsgId, conversationId } = entry;
    this.inFlight.set(conversationId, clientMsgId);
    this.attempts.set(clientMsgId, (this.attempts.get(clientMsgId) ?? 0) + 1);
    const settle = (): void => {
      if (this.inFlight.get(conversationId) === clientMsgId) this.inFlight.delete(conversationId);
      this.pump();
    };
    void this.transmit(entry)
      .then(async (sent) => {
        if (sent === null) return;
        try {
          const ack = await sent.request;
          try {
            await this.options.engine.applySendAck(sent.entry, ack);
          } catch {
            // Not committed: the entry stays and the same clientMsgId goes again later.
            this.delay(clientMsgId, this.backoff(clientMsgId));
          }
        } catch (error) {
          await this.onFailure(sent.entry, error);
        }
      })
      .catch((error: unknown) => {
        this.options.logger.error('outbox settlement failed', { error });
        this.delay(clientMsgId, this.backoff(clientMsgId));
      })
      .finally(settle);
  }

  /**
   * Mark the entry transmitted durably (rule 3), then write the frame. `null` when the frame was
   * not written (the mark failed, the entry is gone, the connection closed meanwhile).
   */
  private async transmit(
    entry: OutboxEntry,
  ): Promise<{ entry: OutboxEntry; request: Promise<Ack> } | null> {
    let current = entry;
    if (entry.transmitted === false) {
      current = { ...entry, transmitted: true };
      // In memory first: an edit made while the mark is being written is an operation already.
      this.entries.set(entry.clientMsgId, current);
      try {
        // Written only while the entry is still in the committed outbox: a delete queued
        // before the mark must not be undone by it.
        if (!(await this.options.engine.markTransmitted(current))) return null;
      } catch {
        this.delay(entry.clientMsgId, this.backoff(entry.clientMsgId));
        return null;
      }
      const now = this.entries.get(entry.clientMsgId);
      if (now?.state !== 'pending' || this.options.ws.state !== 'open') {
        return null;
      }
      current = now;
    }
    const value = create(SendMessageSchema, {
      conversationId: current.conversationId,
      clientMsgId: current.clientMsgId,
      body: current.body,
      metadata: current.metadata,
    });
    if (current.parentId !== undefined) value.parentId = current.parentId;
    if (current.mentions !== undefined) value.mentions = create(MentionsSchema, current.mentions);
    if (current.attachments !== undefined)
      value.attachmentIds = current.attachments.map((a) => a.id);
    return { entry: current, request: this.request({ case: 'sendMessage', value }) };
  }

  /** A request on the open connection; a refusal that says it is gone holds the queue until the next. */
  private async request(body: ClientFrameBody): Promise<Ack> {
    const { ws } = this.options;
    const { welcome } = ws;
    try {
      return await ws.request(body);
    } catch (error) {
      if (isConnectionGone(error)) this.gone = welcome;
      throw error;
    }
  }

  private fireOperation(stored: StoredOperation, messageId: string): void {
    // An edit stored by an older version may hold half a surrogate pair (see `load`).
    const op = stored.body === undefined ? stored : { ...stored, body: wellFormed(stored.body) };
    this.opInFlight.set(messageId, op.opId);
    this.attempts.set(op.opId, (this.attempts.get(op.opId) ?? 0) + 1);
    const settle = (): void => {
      if (this.opInFlight.get(messageId) === op.opId) this.opInFlight.delete(messageId);
      this.pump();
    };
    this.request(operationFrame(op, messageId))
      .then(
        async (ack) => {
          try {
            if (op.kind === 'delete') {
              await this.options.engine.applyDeleteAck(op.conversationId, messageId, ack.rev, op);
            } else {
              await this.options.engine.applyOperationAck(op, ack.rev);
            }
          } catch {
            this.delay(op.opId, this.backoff(op.opId));
          }
        },
        async (error: unknown) => {
          await this.onOperationFailure(op, error);
        },
      )
      .catch((error: unknown) => {
        this.options.logger.error('operation settlement failed', { error });
        this.delay(op.opId, this.backoff(op.opId));
      })
      .finally(settle);
  }

  /** `null`: transient (retry); otherwise the permanent code's name. */
  private classify(id: string, error: unknown): string | null {
    if (!isYankiWsError(error)) {
      this.delay(id, this.backoff(id));
      return null;
    }
    if (isConnectionGone(error)) return null; // held by `gone`, resent on the next open
    const code = error.code;
    if (error.reason === 'protocol' && code !== undefined) {
      if (PERMANENT.has(code) || !isKnownCode(code)) return codeName(code);
      if (code === ErrorCode.RATE_LIMITED) {
        this.delay(id, error.retryAfterMs ?? DEFAULT_RATE_LIMIT_RETRY_MS);
        return null;
      }
    }
    this.delay(id, this.backoff(id));
    return null;
  }

  private async onFailure(entry: OutboxEntry, error: unknown): Promise<void> {
    const { clientMsgId } = entry;
    if (!this.entries.has(clientMsgId)) return;
    const code = this.classify(clientMsgId, error);
    if (code === null) return;
    this.options.logger.info('a send failed permanently', { code });
    try {
      await this.options.engine.failSend(entry, code);
    } catch {
      // Stays pending in the store; this session keeps it failed anyway.
    }
    if (this.entries.has(clientMsgId)) {
      const current = this.entries.get(clientMsgId) ?? entry;
      this.entries.set(clientMsgId, { ...current, state: 'failed', error: code });
      this.emitChanged();
    }
    this.report({ kind: 'send', conversationId: entry.conversationId, clientMsgId, code });
  }

  private async onOperationFailure(op: StoredOperation, error: unknown): Promise<void> {
    const code = this.classify(op.opId, error);
    if (code === null) return;
    this.options.logger.info('an operation failed permanently', { kind: op.kind, code });
    try {
      // Removes the operation (rule 5); reported only once the removal is committed.
      await this.options.engine.failOperation(op, code);
    } catch {
      this.delay(op.opId, this.backoff(op.opId));
      return;
    }
    const failure: OperationFailure = { kind: op.kind, conversationId: op.conversationId, code };
    if (op.messageId !== undefined) failure.messageId = op.messageId;
    this.report(failure);
  }

  private report(failure: OperationFailure): void {
    for (const cause of this.emitter.emit('failed', failure)) {
      this.options.logger.error('an outbox listener threw', { cause });
    }
  }

  private backoff(id: string): number {
    return backoffDelayMs(
      Math.max(0, (this.attempts.get(id) ?? 1) - 1),
      RETRY_BACKOFF,
      this.options.random,
    );
  }

  private delay(id: string, delayMs: number): void {
    this.notBefore.set(id, this.options.timers.now() + Math.max(0, delayMs));
  }

  private emitChanged(): void {
    for (const cause of this.emitter.emit('changed')) {
      this.options.logger.error('an outbox listener threw', { cause });
    }
  }
}

/** The request was refused or lost because its connection is closing or closed. */
function isConnectionGone(error: unknown): boolean {
  return isYankiWsError(error) && (error.reason === 'disconnected' || error.reason === 'closed');
}

/** A mention list in canonical form; an empty one is none. */
function normalizeMentions(mentions: MessageMentions | undefined): MessageMentions | undefined {
  if (mentions === undefined || (mentions.userIds.length === 0 && !mentions.everyone)) {
    return undefined;
  }
  return { userIds: mentions.userIds.map((id) => id.toLowerCase()), everyone: mentions.everyone };
}

function operationFrame(op: StoredOperation, messageId: string): ClientFrameBody {
  const target = { conversationId: op.conversationId, messageId };
  switch (op.kind) {
    case 'edit': {
      const value = create(EditMessageSchema, { ...target, body: op.body ?? '' });
      if (op.mentions !== undefined) value.mentions = create(MentionsSchema, op.mentions);
      return { case: 'editMessage', value };
    }
    case 'delete':
      return { case: 'deleteMessage', value: create(DeleteMessageSchema, target) };
    case 'addReaction':
      return {
        case: 'addReaction',
        value: create(AddReactionSchema, { ...target, emoji: op.emoji ?? '' }),
      };
    case 'removeReaction':
      return {
        case: 'removeReaction',
        value: create(RemoveReactionSchema, { ...target, emoji: op.emoji ?? '' }),
      };
  }
}
