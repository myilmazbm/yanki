import type { ConversationView, MessageLimits, StoredMessage } from '@yanki/core';

/**
 * Whether the user may remove other people's messages here (K5; docs/protocol.md "Silme (M3)"):
 * in a channel, its owner and admins, and the owner of its team (the effective role, P4). In a
 * group or a direct conversation only the sender deletes. The server decides; this only chooses
 * which actions a message's menu offers.
 */
export function isModerator(conversation: ConversationView | undefined): boolean {
  if (conversation?.type !== 'channel') return false;
  const role = conversation.effectiveRole ?? conversation.role;
  return role === 'owner' || role === 'admin';
}

/**
 * Whether the edit window (K5, `Welcome.limits.editWindowSeconds`; 0 = none) still allows an edit
 * of this message at `now` by the local clock. The server's clock decides; a refusal arrives as a
 * failed operation near the message.
 */
export function withinEditWindow(
  message: StoredMessage,
  limits: Readonly<MessageLimits>,
  now: number,
): boolean {
  const window = limits.editWindowSeconds;
  if (window <= 0 || message.createdAt <= 0) return true;
  return now <= message.createdAt + window * 1000;
}
