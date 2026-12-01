import type { MessageView } from '@yanki/core';
import { useEffect, useState } from 'react';
import { useChatClient } from './context.js';
import { normalizeId } from './equality.js';
import { useConversation } from './store.js';

/**
 * The newest message of a conversation's main timeline (no thread reply) this device holds, as the
 * UI shows it (`ChatClient.messageViews`): an own edit or delete still in the queue shows at once
 * (`displayBody`, a `delete` in `pending`). Read again whenever the conversation's
 * `messagesVersion` grows, and only then: one storage read per change of that conversation. The
 * previous value stays while the next is read, so a list row does not flicker. `null` while
 * nothing is held (and before the first read).
 *
 * A send not acknowledged yet is not a message: it is in `ConversationView.outbox`.
 */
export function useLastMessage(conversationId: string): MessageView | null {
  const client = useChatClient();
  const id = normalizeId(conversationId);
  const version = useConversation(id)?.messagesVersion;
  const [last, setLast] = useState<{ readonly id: string; readonly view: MessageView | null }>({
    id,
    view: null,
  });
  useEffect(() => {
    if (version === undefined) return undefined;
    let live = true;
    client.messageViews(id, { limit: 1, roots: true }).then(
      (views) => {
        if (live) setLast({ id, view: views.at(-1) ?? null });
      },
      () => {
        // A closed or failing store: keep what is shown; the next change reads again.
      },
    );
    return () => {
      live = false;
    };
  }, [client, id, version]);
  return last.id === id ? last.view : null;
}
