import { create } from '@bufbuild/protobuf';
import { ErrorCode, SendMessageSchema } from '@yanki/protocol/v1';
import { isYankiWsError } from '../errors.js';
import { createEmitter } from '../events.js';
import type { EventSubscriber } from '../events.js';
import type { Logger } from '../logger.js';
import type { OutboxEntry } from '../storage/Storage.js';
import type { SyncEngine } from '../sync/engine.js';
import { OneShotTimer } from '../sync/timer.js';
import type { TimerHost } from '../time.js';
import { backoffDelayMs } from '../ws/backoff.js';
import type { WsClient } from '../ws/types.js';
import type { SendLimits } from './validate.js';
import { validateSend } from './validate.js';

/**
 * Permanent answers (docs/protocol.md "Gönderim"): the same request gets the same answer, so
 * the entry is marked failed and the next one goes ahead.
 */
const PERMANENT: ReadonlySet<ErrorCode> = new Set([
  ErrorCode.CONFLICT,
  ErrorCode.LIMIT_EXCEEDED,
  ErrorCode.INVALID_FRAME,
  ErrorCode.NOT_FOUND,
  ErrorCode.FORBIDDEN,
]);

const RETRY_BACKOFF = { initialMs: 1_000, maxMs: 30_000, factor: 2, jitter: 0.2 } as const;
const DEFAULT_RATE_LIMIT_RETRY_MS = 1_000;

export interface OutboxOptions {
  engine: SyncEngine;
  ws: WsClient;
  timers: TimerHost;
  random: () => number;
  logger: Logger;
  /** Generates the `clientMsgId` (UUIDv7) of a new message. */
  newId: () => string;
  /** The limits of the current session (`Welcome.limits`), for local validation. */
  limits: () => SendLimits;
}

export interface OutboxEvents extends Record<string, unknown[]> {
  /** The set of entries or the state of one changed. */
  changed: [];
}

/**
 * The durable send queue (docs/protocol.md "Outbox kuralları", T11).
 *
 * - The `clientMsgId` is generated once and stored with the entry; every attempt reuses it.
 * - Per conversation at most ONE send is in flight: the next waits for the previous one's Ack or
 *   permanent error, so a rejected or retried frame cannot reorder a conversation.
 * - Transient failures (rate limit, unavailable, timeout, disconnect) retry with the same
 *   `clientMsgId`; a rate limit waits `retryAfterMs` at least.
 * - The entry is deleted only by the engine's write that applies the Ack's result (or the own
 *   event carrying the same `clientMsgId`); a permanent error marks it failed and keeps it.
 */
export class Outbox implements EventSubscriber<OutboxEvents> {
  private readonly emitter = createEmitter<OutboxEvents>();
  private readonly entries = new Map<string, OutboxEntry>();
  /** `conversationId → clientMsgId` of the send in flight. */
  private readonly inFlight = new Map<string, string>();
  private readonly attempts = new Map<string, number>();
  private readonly notBefore = new Map<string, number>();
  private readonly timer: OneShotTimer;
  private nextOrder = 1;
  private disposed = false;

  constructor(private readonly options: OutboxOptions) {
    this.timer = new OneShotTimer(options.timers);
  }

  on: EventSubscriber<OutboxEvents>['on'] = (event, listener) => this.emitter.on(event, listener);
  once: EventSubscriber<OutboxEvents>['once'] = (event, listener) =>
    this.emitter.once(event, listener);
  off: EventSubscriber<OutboxEvents>['off'] = (event, listener) => {
    this.emitter.off(event, listener);
  };
  listenerCount: EventSubscriber<OutboxEvents>['listenerCount'] = (event) =>
    this.emitter.listenerCount(event);

  /** Resume from the committed outbox (after a restart or a crash). */
  load(entries: readonly OutboxEntry[]): void {
    for (const entry of entries) {
      this.entries.set(entry.clientMsgId, { ...entry });
      if (entry.order >= this.nextOrder) this.nextOrder = entry.order + 1;
    }
    this.emitChanged();
  }

  /** Every entry, send order. */
  list(): OutboxEntry[] {
    return [...this.entries.values()].sort((a, b) => a.order - b.order).map((e) => ({ ...e }));
  }

  /**
   * Queue a message. Resolves with its `clientMsgId` once the entry is durable; the send itself
   * happens when the connection is open and the conversation's previous send is settled.
   *
   * @throws {YankiSendError} when the server would reject the message permanently.
   */
  async send(conversationId: string, body: string, metadata = ''): Promise<string> {
    validateSend(body, metadata, this.options.limits());
    const entry: OutboxEntry = {
      clientMsgId: this.options.newId(),
      conversationId,
      body,
      metadata,
      createdAt: this.options.timers.now(),
      order: this.nextOrder,
      state: 'pending',
    };
    this.nextOrder += 1;
    await this.options.engine.writeOutbox({ put: [entry] });
    this.entries.set(entry.clientMsgId, entry);
    this.emitChanged();
    this.pump();
    return entry.clientMsgId;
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

  /** Drop an entry (typically a failed one). A send already in flight may still be stored. */
  async discard(clientMsgId: string): Promise<void> {
    if (!this.entries.has(clientMsgId)) return;
    await this.options.engine.writeOutbox({ delete: [clientMsgId] });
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

  private forget(clientMsgId: string): void {
    this.entries.delete(clientMsgId);
    this.attempts.delete(clientMsgId);
    this.notBefore.delete(clientMsgId);
  }

  private pump(): void {
    if (this.disposed) return;
    this.timer.clear();
    if (this.options.ws.state !== 'open') return;
    const now = this.options.timers.now();
    const heads = new Map<string, OutboxEntry>();
    for (const entry of this.list()) {
      if (entry.state !== 'pending' || heads.has(entry.conversationId)) continue;
      heads.set(entry.conversationId, entry);
    }
    let wake = Number.POSITIVE_INFINITY;
    for (const [conversationId, head] of heads) {
      if (this.inFlight.has(conversationId)) continue;
      const due = this.notBefore.get(head.clientMsgId) ?? 0;
      if (due > now) {
        wake = Math.min(wake, due);
        continue;
      }
      this.fire(head);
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
    this.options.ws
      .request({
        case: 'sendMessage',
        value: create(SendMessageSchema, {
          conversationId,
          clientMsgId,
          body: entry.body,
          metadata: entry.metadata,
        }),
      })
      .then(
        async (ack) => {
          try {
            await this.options.engine.applySendAck(entry, ack);
          } catch {
            // Not committed: the entry stays and the same clientMsgId goes again later.
            this.delay(clientMsgId, this.backoff(clientMsgId));
          }
        },
        async (error: unknown) => {
          await this.onFailure(entry, error);
        },
      )
      .catch((error: unknown) => {
        this.options.logger.error('outbox settlement failed', { error });
      })
      .finally(settle);
  }

  private async onFailure(entry: OutboxEntry, error: unknown): Promise<void> {
    const { clientMsgId } = entry;
    if (!this.entries.has(clientMsgId)) return;
    if (!isYankiWsError(error)) {
      this.delay(clientMsgId, this.backoff(clientMsgId));
      return;
    }
    if (error.reason === 'disconnected' || error.reason === 'closed') return; // resent on open
    if (error.reason === 'protocol' && error.code !== undefined && PERMANENT.has(error.code)) {
      const failed: OutboxEntry = {
        ...entry,
        state: 'failed',
        error: `ERROR_CODE_${ErrorCode[error.code]}`,
      };
      this.options.logger.info('a send failed permanently', { code: failed.error });
      try {
        await this.options.engine.writeOutbox({ put: [failed] });
      } catch {
        // Stays pending in the store; this session keeps it failed anyway.
      }
      if (this.entries.has(clientMsgId)) {
        this.entries.set(clientMsgId, failed);
        this.emitChanged();
      }
      return;
    }
    if (error.reason === 'protocol' && error.code === ErrorCode.RATE_LIMITED) {
      this.delay(clientMsgId, error.retryAfterMs ?? DEFAULT_RATE_LIMIT_RETRY_MS);
      return;
    }
    this.delay(clientMsgId, this.backoff(clientMsgId));
  }

  private backoff(clientMsgId: string): number {
    return backoffDelayMs(
      Math.max(0, (this.attempts.get(clientMsgId) ?? 1) - 1),
      RETRY_BACKOFF,
      this.options.random,
    );
  }

  private delay(clientMsgId: string, delayMs: number): void {
    this.notBefore.set(clientMsgId, this.options.timers.now() + Math.max(0, delayMs));
  }

  private emitChanged(): void {
    for (const cause of this.emitter.emit('changed')) {
      this.options.logger.error('an outbox listener threw', { cause });
    }
  }
}
