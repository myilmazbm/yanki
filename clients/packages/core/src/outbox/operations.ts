import type { MessageMentions, StoredAttachment, StoredOperationKind } from '../storage/Storage.js';

/**
 * The public types of the operation queue (docs/protocol.md "İşlem kuyruğu (T14)"): the M2 outbox
 * grown into one durable, ordered queue of sends, edits, deletes and reactions.
 */

/**
 * An operation's kind, in the words of the client view's `pending` key ("İstemci görünümünün
 * sözlüğü").
 */
export type OperationKind = 'send' | StoredOperationKind;

/**
 * The message an operation applies to: its id, or, for a send whose `Ack` has not arrived yet,
 * its `clientMsgId` (rule 3: the operation waits until the id is known; an edit or delete made
 * before the send was transmitted rewrites or removes the outbox entry instead).
 */
export type MessageRef = { messageId: string } | { clientMsgId: string };

/**
 * What a send carries beyond body and metadata in M3. A `parentId`, or a non-empty mention list
 * (`userIds` not empty or `everyone: true`), makes it an M3 request (T8); an empty list is the
 * same as none, so a composer may always pass one. See {@link isM3Send}.
 */
export interface SendExtras {
  /** The thread root: the send is a reply. */
  parentId?: string;
  /** The typed mention list (T4); `<@id>` tokens in the body only mark where. */
  mentions?: MessageMentions;
  /**
   * M4 (T10, T12): the files of a file message, the completed uploads' attachment objects (at
   * most 10, distinct ids), in order; the body is then an optional caption and may be empty. A
   * non-empty list makes the send an M4 request: it waits in the queue (holding the later sends
   * of its conversation) while the connection's level is below 4. The upload module
   * (`@yanki/core/uploads`) calls this once every upload of a selection has completed.
   */
  attachments?: readonly StoredAttachment[];
}

/** Whether `extras` make a send an M3 request (the condition of {@link SendExtras}). */
export function isM3Send(extras: SendExtras | undefined): boolean {
  if (extras === undefined) return false;
  if (extras.parentId !== undefined) return true;
  const mentions = extras.mentions;
  return mentions !== undefined && (mentions.userIds.length > 0 || mentions.everyone);
}

/**
 * An operation that failed permanently (rule 5): it is not sent again and the user is told. For a
 * send the outbox entry stays as "failed" (M2); edits, deletes and reactions leave the queue and
 * their pending layer goes. Operations depending on a failed send fail with it and are not
 * reported separately (rule 4).
 */
export interface OperationFailure {
  kind: OperationKind;
  conversationId: string;
  messageId?: string;
  clientMsgId?: string;
  /**
   * The `yanki.v1.ErrorCode` name (`ERROR_CODE_FORBIDDEN`, …), or `ERROR_CODE_<number>` for a
   * code this client does not know (permanent by rule, P1).
   */
  code: string;
}
