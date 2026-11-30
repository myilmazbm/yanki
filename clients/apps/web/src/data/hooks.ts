import { useDirectoryUser } from '@yanki/hooks';
import { useSyncExternalStore } from 'react';
import { useT } from '../ui/index.ts';
import { dataMessages } from './messages.ts';

/**
 * A user's display name: the name once the directory answered, a sober placeholder before
 * ("User") and for an id the directory does not know ("Unknown user"). Never an error: the
 * directory opens with the server's feature level 3 and may be unreachable for a while.
 */
export function useUserName(userId: string | undefined): string {
  const t = useT(dataMessages);
  const user = useDirectoryUser(userId);
  if (user === null) return t('userUnknown');
  return user?.displayName ?? t('userPending');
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
