import { useParams, useRouter } from '@tanstack/react-router';
import type { ChatState, ConversationView, StoredAttachment, StoredMessage } from '@yanki/core';
import { useChatSelector } from '@yanki/hooks';
import type { Translate } from '@yanki/i18n';
import { brand } from '@yanki/tokens';
import { useEffect, useRef } from 'react';
import type { ReactNode } from 'react';
import {
  nameWithTeam,
  useChatClient,
  useDirectoryCache,
  usePageReadable,
  useUnreadConversationCount,
} from '../../data/index.ts';
import type { DirectoryLookup } from '../../data/index.ts';
import {
  desktopClearNotifications,
  desktopNotify,
  desktopSetUnread,
  startDesktop,
} from '../../platform/desktop.ts';
import { getSessionState, subscribeSession } from '../../platform/lifecycle.ts';
import type { SessionState } from '../../platform/lifecycle.ts';
import { textMessages } from '../../text/messages.ts';
import { fileLine, plainText } from '../../text/plainText.ts';
import { useFormatters, useT } from '../../ui/index.ts';
import type settingsCatalog from './i18n.tr.ts';
import { settingsMessages } from './messages.ts';
import { MessageNotifier } from './notifier.ts';
import { getNotifyPrefs, notificationsAllowed } from './notifyPrefs.ts';
import type { NotifyContent } from './notifyPrefs.ts';

type T = Translate<typeof settingsCatalog>;

const allConversations = (state: ChatState): readonly ConversationView[] => state.conversations;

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

/** Draws nothing; keeps the page title and the notifications in step with the store. */
export function TabNotifier() {
  useTitleCounter();
  useMessageNotifications();
  return null;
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

/** Code points of message text a notification carries at most. */
const MAX_BODY = 120;

function nameOf(lookup: DirectoryLookup, t: T): string {
  return lookup?.displayName ?? t('notifyUser');
}

/** Title and body by the user's choice of content (settings). */
export function describe(
  view: ConversationView,
  message: StoredMessage,
  lookup: (userId: string) => DirectoryLookup,
  t: T,
  /** The shared word of a mention of everyone (`textMessages`, "@" included). */
  everyone: string,
  content: NotifyContent,
  /** The name of a channel's team when the team list holds it: the title carries it (P20 (fz)). */
  teamName?: string,
  /** A file message's line (`fileLine` with the shared words; M4): its files, then its caption. */
  files?: (attachments: readonly StoredAttachment[], caption: string) => string,
): { title: string; body: string } {
  if (content === 'hidden') return { title: brand.name, body: t('notifyHiddenBody') };
  const senderLookup = lookup(message.senderId);
  const sender = nameOf(senderLookup, t);
  // The kind is not known yet (no `/sync` row came in the notifier's wait): no conversation name
  // is guessed; the product and the sender's name are right for a direct one and a group alike.
  const known = view.type !== undefined;
  if (!known && content === 'sender') {
    return {
      title: brand.name,
      body: t('notifySender', { name: sender, text: t('notifyNewMessage') }),
    };
  }
  // A direct conversation is titled by the sender's name; while it is not known (the directory
  // did not answer in the notifier's wait) the product's name, never the placeholder word.
  const conversation =
    view.type === 'dm'
      ? (senderLookup?.displayName ?? brand.name)
      : nameWithTeam(
          view.title !== undefined && view.title !== ''
            ? view.title
            : t(view.general === true ? 'notifyGeneral' : 'notifyGroup'),
          view.type === 'channel' ? teamName : undefined,
        );
  if (content === 'sender') return { title: conversation, body: t('notifyNewMessage') };
  const caption = plainText(
    message.body,
    message.mentions,
    { user: (id) => nameOf(lookup(id), t), everyone },
    MAX_BODY,
  );
  // A file message names its files, then its caption (M4); a line is never empty.
  const text =
    (message.attachments !== undefined && files !== undefined
      ? files(message.attachments, caption)
      : caption) || t('notifyNewMessage');
  return {
    title: known ? conversation : brand.name,
    body: view.type === 'dm' ? text : t('notifySender', { name: sender, text }),
  };
}

function useMessageNotifications(): void {
  const client = useChatClient();
  const directory = useDirectoryCache();
  const router = useRouter();
  const t = useT(settingsMessages);
  const words = useT(textMessages);
  const everyone = words('everyone');
  const readable = usePageReadable();
  const { conversationId: open } = useParams({ strict: false });
  const conversations = useChatSelector(allConversations);

  // What the notifier reads at the moment it decides, not when it was made.
  const live = useRef({ readable, open, t, everyone, words });
  useEffect(() => {
    live.current = { readable, open, t, everyone, words };
  }, [readable, open, t, everyone, words]);

  // One notifier per running client (a new session is a new client with its own baseline). It
  // lives in effects only: it reads refs when it decides, never while rendering.
  const notifier = useRef<MessageNotifier | null>(null);
  useEffect(() => {
    // Inside the desktop shell: a clicked notice or a `yanki://` link opens its path here.
    startDesktop((path) => {
      router.history.push(path);
    });
  }, [router]);
  useEffect(() => {
    notifier.current = new MessageNotifier({
      listMessages: (id, query) => client.listMessages(id, query),
      selfId: () => client.store.getState().userId,
      allowed: () => notificationsAllowed(client.store.getState().userId),
      viewing: (id) => live.current.readable && live.current.open === id,
      nameReady: (userId, timeoutMs) =>
        new Promise<void>((resolve) => {
          if (directory.get(userId) !== undefined || timeoutMs <= 0) {
            resolve();
            return;
          }
          let off = (): void => undefined;
          const timer = setTimeout(finish, timeoutMs);
          function finish(): void {
            off();
            clearTimeout(timer);
            resolve();
          }
          off = directory.subscribe(userId, finish);
          directory.request([userId]);
        }),
      show: (view, message) => {
        const state = client.store.getState();
        const { content } = getNotifyPrefs(state.userId);
        const team =
          view.teamId === undefined
            ? undefined
            : state.teams.find((entry) => entry.team.id === view.teamId)?.team.name;
        const { title, body } = describe(
          view,
          message,
          (id) => directory.get(id),
          live.current.t,
          live.current.everyone,
          content,
          team,
          (files, caption) => fileLine(live.current.words, files, caption),
        );
        if (desktopNotify(view.id, title, body, view.id)) return;
        let shown: Notification;
        try {
          // `tag`: a newer message of the same conversation replaces the older notification.
          shown = new Notification(title, { body, tag: view.id });
        } catch {
          return;
        }
        track(shown);
        shown.onclick = () => {
          window.focus();
          shown.close();
          void router.navigate({
            to: '/chat/$conversationId',
            params: { conversationId: view.id },
          });
        };
      },
    });
    return () => {
      notifier.current?.dispose();
      notifier.current = null;
    };
  }, [client, directory, router]);

  useEffect(() => {
    notifier.current?.update(conversations);
  }, [client, conversations]);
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
