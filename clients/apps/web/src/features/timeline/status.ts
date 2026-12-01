import { useState } from 'react';
import { useConversation, useConversationIds, useRealtimeState } from '../../data/index.ts';

type ConversationView = NonNullable<ReturnType<typeof useConversation>>;

/** What the screen knows about the open conversation. */
export type ConversationStatus =
  | { readonly kind: 'pending' }
  /** Not in the store although it should be: unknown to the user, or they are no longer a member. */
  | { readonly kind: 'unknown' }
  | { readonly kind: 'known'; readonly view: ConversationView };

/**
 * The open conversation's view, and whether its absence means something. A conversation the store
 * knew and then dropped (the user was removed: the protocol drops it from the list) is unknown at
 * once. One it never knew is unknown once the realtime connection is up and the list holds
 * conversations; before that the list may still be on its way (a first start on this device).
 */
export function useConversationStatus(conversationId: string): ConversationStatus {
  const view = useConversation(conversationId);
  const listed = useConversationIds().length > 0;
  const open = useRealtimeState() === 'open';
  const [known, setKnown] = useState<string>();
  if (view !== undefined) {
    if (known !== conversationId) setKnown(conversationId);
    return { kind: 'known', view };
  }
  return known === conversationId || (open && listed) ? { kind: 'unknown' } : { kind: 'pending' };
}
