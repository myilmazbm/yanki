import { useRouter } from '@tanstack/react-router';
import type { ChatState, ConversationView } from '@yanki/core';
import { brand } from '@yanki/tokens';
import { Suspense, useEffect, useState } from 'react';
import type { ReactNode } from 'react';
import { useChatClient, useUnreadConversationCount } from '../../data/index.ts';
import {
  desktopClearNotifications,
  desktopSetUnread,
  startDesktop,
} from '../../platform/desktop.ts';
import { getSessionState, subscribeSession } from '../../platform/lifecycle.ts';
import type { SessionState } from '../../platform/lifecycle.ts';
import { idle } from '../../shell/lazyPart.ts';
import { PartBoundary } from '../../shell/PartBoundary.tsx';
import { useFormatters } from '../../ui/index.ts';
import { notificationsPart } from './parts.ts';

const MessageNotifications = notificationsPart.Component;

/**
 * The shell gate of the browser tab (`platform/lifecycle.ts`): the shell, and beside it the page
 * title's counter and the message notifications, for as long as the chat client runs.
 */
export function TabGate({ children }: { readonly children: ReactNode }) {
  return (
    <>
      {children}
      <TabNotifier />
    </>
  );
}

/**
 * Draws nothing; keeps the page title and the notifications in step with the store. The page
 * title is kept from the first render. The notifications are a lazy part (out of the first load,
 * `notifications.tsx`), drawn in the page's first idle period: what the device holds at the first
 * render is their starting point, taken here, so a message that arrives before their code does is
 * still announced once it is there, as it was when the notifier started at the first render
 * (what the device catches up on at sign-in is not announced). Code that cannot be loaded says
 * nothing (there is nothing to show in its place) and is tried again when the connection is back.
 */
export function TabNotifier() {
  useTitleCounter();
  const router = useRouter();
  const client = useChatClient();
  useEffect(() => {
    // Inside the desktop shell: a clicked notice or a `yanki://` link opens its path here.
    startDesktop((path) => {
      router.history.push(path);
    });
  }, [router]);
  // One starting point per running client (a new session is a new client with its own).
  const [start, setStart] = useState(() => ({ client, conversations: conversationsOf(client) }));
  if (start.client !== client) setStart({ client, conversations: conversationsOf(client) });
  const [later, setLater] = useState(false);
  useEffect(() => {
    let live = true;
    void idle().then(() => {
      if (live) setLater(true);
    });
    return () => {
      live = false;
    };
  }, []);
  if (!later) return null;
  return (
    <PartBoundary quiet>
      <Suspense fallback={null}>
        <MessageNotifications baseline={start.conversations} track={track} />
      </Suspense>
    </PartBoundary>
  );
}

function conversationsOf(client: {
  readonly store: { getState: () => ChatState };
}): readonly ConversationView[] {
  return client.store.getState().conversations;
}

/**
 * The page title carries how many conversations count as unread, by the shared hooks' rule
 * (`useUnreadConversationCount`, P20 (bj): not muted, and unread at notify level "all", or
 * mentioned at level "mentions"; never at "none"): "(3) Yankı".
 */
function useTitleCounter(): void {
  const count = useUnreadConversationCount();
  const format = useFormatters();
  const title = count > 0 ? `(${format.number(count)}) ${brand.name}` : brand.name;
  useEffect(() => {
    document.title = title;
  }, [title]);
  useEffect(() => {
    desktopSetUnread(count);
  }, [count]);
  useEffect(
    () => () => {
      document.title = brand.name;
    },
    [],
  );
}

/** The notifications this page showed and that are still open. */
const shownNotifications = new Set<Notification>();

function track(notification: Notification): void {
  shownNotifications.add(notification);
  notification.addEventListener('close', () => {
    shownNotifications.delete(notification);
  });
}

/** Closes every notification this page showed and that is still open. */
export function closeShownNotifications(): void {
  desktopClearNotifications();
  for (const notification of shownNotifications) notification.close();
  shownNotifications.clear();
}

/**
 * Closes the notifications shown in this page when the session ends by the user's sign-out or by
 * revocation (P20 (bk)): the next user of a shared computer does not find the previous one's
 * messages on the screen. An expired session keeps them (K11 (d)). Returns the function that stops
 * watching.
 */
export function watchSessionEnd(
  session: {
    readonly subscribe: (listener: () => void) => () => void;
    readonly get: () => SessionState;
  } = { subscribe: subscribeSession, get: getSessionState },
  close: () => void = closeShownNotifications,
): () => void {
  let previous = session.get().status;
  return session.subscribe(() => {
    const state = session.get();
    if (state.status === 'signed-out' && previous === 'signed-in' && state.ended !== 'expired')
      close();
    previous = state.status;
  });
}
