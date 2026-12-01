import type { ChatClient, ChatState, ConversationView } from '@yanki/core';
import { useEffect, useState } from 'react';
import { useChatClient } from './context.js';
import { normalizeId } from './equality.js';
import { useChatSelector, useConversation } from './store.js';

const asked = new WeakSet<ChatClient>();

function selectListSynced(state: ChatState): boolean {
  return state.listSynced;
}

/**
 * `true` once a `/sync` answered and was applied since the client started (`ChatState.listSynced`):
 * the conversation list is the server's. With `needed`, a `/sync` is asked for once per client
 * (`ChatClient.reconcile` joins one already scheduled); one that fails is retried by the engine
 * with its back-off, and the flag stays `false` until one succeeds.
 */
export function useListSynced(needed = true): boolean {
  const client = useChatClient();
  const synced = useChatSelector(selectListSynced);
  useEffect(() => {
    if (!needed || synced || asked.has(client)) return;
    asked.add(client);
    client.reconcile().catch(() => undefined);
  }, [client, needed, synced]);
  return synced;
}

/** What a screen knows about one conversation. */
export type ConversationStatus =
  | { readonly kind: 'known'; readonly view: ConversationView }
  /** The list may still be on its way (the first synchronisation of a new start). */
  | { readonly kind: 'pending' }
  /** Not in the list although it is synchronised: unknown, or the user is no longer a member. */
  | { readonly kind: 'unknown' };

/**
 * A conversation's view, and whether its absence means something. One the store knew and then
 * dropped (the user was removed: the protocol drops it from the list) is unknown at once. One it
 * never knew (a link to a conversation this device has not seen) is unknown only once a `/sync`
 * succeeded ({@link useListSynced}); until then, also while `/sync` keeps failing, it is pending,
 * so a link does not say "not found" before the server's list was read.
 */
export function useConversationStatus(conversationId: string): ConversationStatus {
  const id = normalizeId(conversationId);
  const view = useConversation(id);
  const [known, setKnown] = useState<string>();
  const synced = useListSynced(view === undefined && known !== id);
  if (view !== undefined) {
    if (known !== id) setKnown(id);
    return { kind: 'known', view };
  }
  return known === id || synced ? { kind: 'unknown' } : { kind: 'pending' };
}
