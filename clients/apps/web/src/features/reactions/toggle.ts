import type { ChatClient, MessageView } from '@yanki/core';
import type { FailureLog } from '../../data/index.ts';
import { shownReaction } from './reactionState.ts';

/**
 * Adds the user's reaction with `emoji`, or removes it when the chip shows it as theirs. "Unknown"
 * counts as not reacted: the add is idempotent on the server (docs/protocol.md "Benim tepkim").
 * The change is a queued operation; it shows at once (the pending layer) and a refusal comes back
 * near the message. Resolves once queued; rejects when it could not be queued.
 */
export function toggleReaction(
  client: ChatClient,
  failures: FailureLog,
  view: MessageView,
  emoji: string,
): Promise<void> {
  const ref = view.id === undefined ? { clientMsgId: view.clientMsgId } : { messageId: view.id };
  failures.forget(view.conversationId, ref, view.clientMsgId);
  return shownReaction(view, emoji).mine === 'yes'
    ? client.removeReaction(view.conversationId, ref, emoji)
    : client.addReaction(view.conversationId, ref, emoji);
}
