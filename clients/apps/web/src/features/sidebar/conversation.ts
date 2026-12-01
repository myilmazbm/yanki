import type { ConversationView, StoredMessage } from '@yanki/core';
import type { Translate } from '@yanki/i18n';
import { useEffect, useState } from 'react';
import type sidebarCatalog from './i18n.tr.ts';
import { useChatClient, useUserName } from '../../data/index.ts';
import { useT } from '../../ui/index.ts';
import { sidebarMessages } from './messages.ts';

/**
 * A conversation's name as the list shows it: the other person's name for a direct conversation
 * (a placeholder until the directory answers), the title of a group or channel, a fallback for a
 * group without one and for a team's General channel (which has no title on the wire).
 */
export function useConversationName(view: ConversationView | undefined): string {
  const t = useT(sidebarMessages);
  const peerName = useUserName(view?.type === 'dm' ? view.dmPeerId : undefined);
  return conversationName(view, peerName, t);
}

/** The rule of {@link useConversationName}, given the peer's name already looked up. */
export function conversationName(
  view: ConversationView | undefined,
  peerName: string,
  t: Translate<typeof sidebarCatalog>,
): string {
  if (view?.type === 'dm') return peerName;
  if (view?.title !== undefined && view.title !== '') return view.title;
  if (view?.general === true) return t('generalChannel');
  return t('untitledGroup');
}

/**
 * The newest message of the main timeline (no thread reply) this device holds of a conversation,
 * read again whenever the conversation's messages version grows (and only then): one storage read
 * per change of that conversation. The previous value stays shown while the next is read, so a
 * row does not flicker.
 *
 * `null` while nothing is held. The client's public read (`ChatClient.listMessages`) is used
 * because no hook gives a conversation's last message yet; see the package report. It reads the
 * stored layer, so an own edit or delete shows once acknowledged, until a hook gives the message
 * view.
 */
export function useLastMessage(
  conversationId: string,
  messagesVersion: number,
): StoredMessage | null {
  const client = useChatClient();
  const [last, setLast] = useState<{ readonly id: string; readonly message: StoredMessage | null }>(
    { id: conversationId, message: null },
  );
  useEffect(() => {
    let live = true;
    client.listMessages(conversationId, { limit: 1, roots: true }).then(
      (messages) => {
        if (live) setLast({ id: conversationId, message: messages.at(-1) ?? null });
      },
      () => {
        // A closed or failing store: keep what is shown; the next change reads again.
      },
    );
    return () => {
      live = false;
    };
  }, [client, conversationId, messagesVersion]);
  return last.id === conversationId ? last.message : null;
}
