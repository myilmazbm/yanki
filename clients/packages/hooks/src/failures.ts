import type { ChatClient, MessageRef, OperationFailure } from '@yanki/core';
import { useCallback, useEffect, useSyncExternalStore } from 'react';
import { useChatClient } from './context.js';
import { normalizeId } from './equality.js';

/** A failed edit, delete or reaction as the screens show it near its message. */
export interface FailureNote extends OperationFailure {
  /** Increasing per note: tells two failures of one message apart. */
  readonly serial: number;
}

/** Notes kept (the oldest go first); a note goes earlier when dismissed or replaced. */
const MAX_NOTES = 50;

/**
 * The permanent failures of edits, deletes and reactions (docs/protocol.md "İşlem kuyruğu (T14)"
 * rule 5, P20 (be)): the operation has left the queue, its message is back at its server state,
 * and the user is told once, near the message. The log listens to the client's `operationFailed`
 * from its first use for the life of the client and keeps the latest note per message until the
 * user dismisses it or a new operation on that message is queued ({@link FailureLog.forget}). A
 * failed send is not here: it stays in the outbox as `failed` (M2).
 */
export class FailureLog {
  private notes: readonly FailureNote[] = [];
  private serial = 0;
  private readonly listeners = new Set<() => void>();
  private readonly failureListeners = new Set<(note: FailureNote) => void>();

  constructor(client: ChatClient) {
    client.on('operationFailed', (failure) => {
      this.add(failure);
    });
  }

  readonly subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  };

  /** Calls `listener` once per new failure (an announcement). */
  onFailure(listener: (note: FailureNote) => void): () => void {
    this.failureListeners.add(listener);
    return () => {
      this.failureListeners.delete(listener);
    };
  }

  /** The latest note of a message, by its id or the `clientMsgId` of its send. */
  find(conversationId: string, messageId?: string, clientMsgId?: string): FailureNote | undefined {
    const cid = normalizeId(conversationId);
    const mid = messageId === undefined ? undefined : normalizeId(messageId);
    for (let index = this.notes.length - 1; index >= 0; index -= 1) {
      const note = this.notes[index];
      if (note === undefined || normalizeId(note.conversationId) !== cid) continue;
      if (mid !== undefined && note.messageId !== undefined && normalizeId(note.messageId) === mid)
        return note;
      if (clientMsgId !== undefined && note.clientMsgId === clientMsgId) return note;
    }
    return undefined;
  }

  dismiss(note: FailureNote): void {
    this.replace(this.notes.filter((candidate) => candidate.serial !== note.serial));
  }

  /** A new operation on this message is queued: its old note goes. */
  forget(conversationId: string, ref: MessageRef, clientMsgId?: string): void {
    const note =
      'messageId' in ref
        ? this.find(conversationId, ref.messageId, clientMsgId)
        : this.find(conversationId, undefined, ref.clientMsgId);
    if (note !== undefined) this.dismiss(note);
  }

  private add(failure: OperationFailure): void {
    // Rule 4: a failed send's own operations fail with it, told by the send's failure (it stays
    // in the outbox); a failed send is not a note here.
    if (failure.kind === 'send') return;
    this.serial += 1;
    const note: FailureNote = { ...failure, serial: this.serial };
    this.replace([...this.notes, note].slice(-MAX_NOTES));
    for (const listener of [...this.failureListeners]) listener(note);
  }

  private replace(notes: readonly FailureNote[]): void {
    this.notes = notes;
    for (const listener of [...this.listeners]) listener();
  }
}

const logs = new WeakMap<ChatClient, FailureLog>();

/** The failure log of a client: created, and listening, at its first use. */
export function failureLogOf(client: ChatClient): FailureLog {
  let log = logs.get(client);
  if (log === undefined) {
    log = new FailureLog(client);
    logs.set(client, log);
  }
  return log;
}

/** The running client's {@link FailureLog} (it starts listening at the first call). */
export function useFailureLog(): FailureLog {
  return failureLogOf(useChatClient());
}

/**
 * The latest failed edit, delete or reaction of one message (by its id, or the `clientMsgId` of
 * its send), `undefined` without one. Re-renders only when that changes.
 */
export function useOperationFailure(
  conversationId: string,
  messageId: string | undefined,
  clientMsgId: string | undefined,
): FailureNote | undefined {
  const log = useFailureLog();
  const getSnapshot = useCallback(
    () => log.find(conversationId, messageId, clientMsgId),
    [log, conversationId, messageId, clientMsgId],
  );
  return useSyncExternalStore(log.subscribe, getSnapshot);
}

/** Calls `listener` once for every new failure while mounted (to announce it). */
export function useOperationFailureListener(listener: (note: FailureNote) => void): void {
  const log = useFailureLog();
  useEffect(() => log.onFailure(listener), [log, listener]);
}
