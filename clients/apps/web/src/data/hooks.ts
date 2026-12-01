import type { ConversationView } from '@yanki/core';
import { useDirectoryUser } from '@yanki/hooks';
import { useCallback, useSyncExternalStore } from 'react';
import { useT } from '../ui/index.ts';
import { dataMessages } from './messages.ts';

/**
 * A user's display name: the name once the directory answered, "Loading name" before (a string
 * for labels and running text; where the name is drawn on its own, `NamePlaceholder` is drawn
 * instead while `useDirectoryUser` is `undefined`), and "Unknown user" for an id the directory
 * does not know. Never an error: the directory opens with the server's feature level 3 and may
 * be unreachable for a while.
 */
export function useUserName(userId: string | undefined): string {
  const t = useT(dataMessages);
  const user = useDirectoryUser(userId);
  if (user === null) return t('userUnknown');
  return user?.displayName ?? t('userPending');
}

/**
 * A conversation's name, by one rule wherever it is shown (the list, the conversation's header):
 * the other person's name for a direct conversation (`peerName`), the title of a group or
 * channel, "General" for a team's General channel (it has no title on the wire), a fallback for a
 * group without one, and "Loading name" while the kind is not known yet (no `/sync` row).
 */
export function useConversationNamer(): (
  view: ConversationView | undefined,
  peerName: string,
) => string {
  const t = useT(dataMessages);
  return useCallback(
    (view, peerName) => {
      if (view?.type === 'dm') return peerName;
      // Known only from a live message so far (no `/sync` row): neither kind is guessed.
      if (view !== undefined && view.type === undefined) return t('userPending');
      if (view?.title !== undefined && view.title !== '') return view.title;
      if (view?.general === true) return t('generalChannel');
      return t('untitledGroup');
    },
    [t],
  );
}

/** {@link useConversationNamer} for one conversation, the peer's name read from the directory. */
export function useConversationName(view: ConversationView | undefined): string {
  const name = useConversationNamer();
  const peerName = useUserName(view?.type === 'dm' ? view.dmPeerId : undefined);
  return name(view, peerName);
}

function subscribeReadable(listener: () => void): () => void {
  document.addEventListener('visibilitychange', listener);
  window.addEventListener('focus', listener);
  window.addEventListener('blur', listener);
  return () => {
    document.removeEventListener('visibilitychange', listener);
    window.removeEventListener('focus', listener);
    window.removeEventListener('blur', listener);
  };
}

function readable(): boolean {
  return document.visibilityState === 'visible' && document.hasFocus();
}

/**
 * The user can read the page now: it is visible and has the focus. The timeline passes it as
 * `readable`, so messages that scroll by in a background tab do not count as read.
 */
export function usePageReadable(): boolean {
  return useSyncExternalStore(subscribeReadable, readable);
}
