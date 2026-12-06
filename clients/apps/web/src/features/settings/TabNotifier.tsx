import { useParams, useRouter } from '@tanstack/react-router';
import type { ChatState, ConversationView } from '@yanki/core';
import { brand } from '@yanki/tokens';
import { useCallback, useEffect, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { useChatClient, useUnreadConversationCount } from '../../data/index.ts';
import {
  desktopClearNotifications,
  desktopSetUnread,
  startDesktop,
} from '../../platform/desktop.ts';
import { useConnectionState } from '../../platform/connection.ts';
import { getSessionState, subscribeSession } from '../../platform/lifecycle.ts';
import type { SessionState } from '../../platform/lifecycle.ts';
import { idle } from '../../shell/lazyPart.ts';
import { fileLine, plainText } from '../../text/plainText.ts';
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

/** The text forms the notifications part is given (it imports neither the router nor the parser). */
const LINES = { plainText, fileLine };

/** After a failed load, the next try waits this long, doubled per failure up to the cap. */
const RETRY_FIRST_MS = 5_000;
const RETRY_MAX_MS = 300_000;

/**
 * Draws nothing; keeps the page title and the notifications in step with the store. The page
 * title is kept from the first render. The notifications are a lazy part (out of the first load,
 * `notifications.tsx`), loaded in the page's first idle period and drawn once their code is there
 * (so loading them never suspends or throws here): what the device holds at the first render is
 * their starting point, taken here, so a message that arrives before their code does is still
 * announced once it is there, as it was when the notifier started at the first render (what the
 * device catches up on at sign-in is not announced). Code that cannot be loaded is tried again
 * (after 5 s, doubled up to 5 min, at once when the connection is back; nothing while offline),
 * and then starts from what the store holds at that moment: what arrived while it was missing is
 * not announced late, in one burst.
 */
export function TabNotifier() {
  useTitleCounter();
  const router = useRouter();
  const client = useChatClient();
  const online = useConnectionState() === 'online';
  // Given to the notifications part (see `LINES`).
  const { conversationId: open } = useParams({ strict: false });
  const openConversation = useCallback(
    (conversationId: string) => {
      void router.navigate({ to: '/chat/$conversationId', params: { conversationId } });
    },
    [router],
  );
  useEffect(() => {
    // Inside the desktop shell: a clicked notice or a `yanki://` link opens its path here.
    startDesktop((path) => {
      router.history.push(path);
    });
  }, [router]);
  // One starting point per running client (a new session is a new client with its own).
  const [start, setStart] = useState(() => ({ client, conversations: conversationsOf(client) }));
  if (start.client !== client) setStart({ client, conversations: conversationsOf(client) });
  // The code is there: `late` is the starting point taken then, when it came after a failure.
  const [loaded, setLoaded] = useState<{
    readonly late: {
      readonly client: unknown;
      readonly conversations: readonly ConversationView[];
    } | null;
  } | null>(null);
  const [failures, setFailures] = useState(0);
  const wasOnline = useRef(online);
  useEffect(() => {
    const reconnected = online && !wasOnline.current;
    wasOnline.current = online;
    if (loaded !== null || (failures > 0 && !online)) return undefined;
    let live = true;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const delay =
      failures === 0 || reconnected
        ? 0
        : Math.min(RETRY_FIRST_MS * 2 ** (failures - 1), RETRY_MAX_MS);
    const wait =
      delay === 0
        ? Promise.resolve()
        : new Promise<void>((resolve) => {
            timer = setTimeout(resolve, delay);
          });
    void wait
      .then(() => idle())
      .then(() => (live ? notificationsPart.preload() : false))
      .then((done) => {
        if (!live) return;
        if (!done) {
          setFailures((count) => count + 1);
          return;
        }
        setLoaded({
          late: failures === 0 ? null : { client, conversations: conversationsOf(client) },
        });
      });
    return () => {
      live = false;
      if (timer !== undefined) clearTimeout(timer);
    };
  }, [loaded, failures, online, client]);
  if (loaded === null) return null;
  const baseline =
    loaded.late !== null && loaded.late.client === client
      ? loaded.late.conversations
      : start.conversations;
  return (
    <MessageNotifications
      baseline={baseline}
      track={track}
      open={open}
      openConversation={openConversation}
      lines={LINES}
    />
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
