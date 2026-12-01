import { useParams, useRouter } from '@tanstack/react-router';
import type { ChatState, ConversationView, StoredMessage } from '@yanki/core';
import { useChatSelector } from '@yanki/hooks';
import type { Translate } from '@yanki/i18n';
import { brand } from '@yanki/tokens';
import { useEffect, useRef } from 'react';
import type { ReactNode } from 'react';
import {
  useChatClient,
  useDirectoryCache,
  usePageReadable,
  useUnreadConversationCount,
} from '../../data/index.ts';
import type { DirectoryLookup } from '../../data/index.ts';
import { useFormatters, useT } from '../../ui/index.ts';
import type settingsCatalog from './i18n.tr.ts';
import { settingsMessages } from './messages.ts';
import { MessageNotifier } from './notifier.ts';
import { getNotifyPrefs, notificationsAllowed } from './notifyPrefs.ts';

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
 * The page title carries how many conversations have unread messages, by the hooks' rule
 * (`useUnreadConversationCount`: unread and not muted): "(3) Yankı".
 */
function useTitleCounter(): void {
  const count = useUnreadConversationCount();
  const format = useFormatters();
  const title = count > 0 ? `(${format.number(count)}) ${brand.name}` : brand.name;
  useEffect(() => {
    document.title = title;
  }, [title]);
  useEffect(
    () => () => {
      document.title = brand.name;
    },
    [],
  );
}

/** Code points of message text a notification carries at most. */
const MAX_BODY = 120;

/**
 * Plain text of a message body for a notification: mention tokens as `@name`, the K12 markers
 * dropped, whitespace collapsed, cut. A notification shows text, never markup.
 */
function plainText(body: string, nameOf: (id: string) => string): string {
  const text = body
    .slice(0, 1_000)
    .replace(/<@([\w-]+)>/g, (_token, id: string) => `@${nameOf(id)}`)
    .replace(/\[([^\]\n]*)\]\([^)\n]*\)/g, '$1')
    .replace(/[*_~`>#]+/g, '')
    .replace(/\s+/g, ' ')
    .trim();
  const points = Array.from(text);
  return points.length > MAX_BODY ? `${points.slice(0, MAX_BODY).join('').trimEnd()}…` : text;
}

function nameOf(lookup: DirectoryLookup, t: T): string {
  return lookup?.displayName ?? t('notifyUser');
}

/** Title and body by the user's choice of content (settings). */
export function describe(
  view: ConversationView,
  message: StoredMessage,
  lookup: (userId: string) => DirectoryLookup,
  t: T,
): { title: string; body: string } {
  const content = getNotifyPrefs().content;
  if (content === 'hidden') return { title: brand.name, body: t('notifyHiddenBody') };
  const sender = nameOf(lookup(message.senderId), t);
  const conversation =
    view.type === 'dm'
      ? sender
      : view.title !== undefined && view.title !== ''
        ? view.title
        : t(view.general === true ? 'notifyGeneral' : 'notifyGroup');
  if (content === 'sender') return { title: conversation, body: t('notifyNewMessage') };
  const text = plainText(message.body, (id) =>
    id === 'everyone' ? t('notifyEveryone') : nameOf(lookup(id), t),
  );
  return {
    title: conversation,
    body: view.type === 'dm' ? text : t('notifySender', { name: sender, text }),
  };
}

function useMessageNotifications(): void {
  const client = useChatClient();
  const directory = useDirectoryCache();
  const router = useRouter();
  const t = useT(settingsMessages);
  const readable = usePageReadable();
  const { conversationId: open } = useParams({ strict: false });
  const conversations = useChatSelector(allConversations);

  // What the notifier reads at the moment it decides, not when it was made.
  const live = useRef({ readable, open, t });
  useEffect(() => {
    live.current = { readable, open, t };
  }, [readable, open, t]);

  // One notifier per running client (a new session is a new client with its own baseline). It
  // lives in effects only: it reads refs when it decides, never while rendering.
  const notifier = useRef<MessageNotifier | null>(null);
  useEffect(() => {
    notifier.current = new MessageNotifier({
      listMessages: (id, query) => client.listMessages(id, query),
      selfId: () => client.store.getState().userId,
      allowed: notificationsAllowed,
      viewing: (id) => live.current.readable && live.current.open === id,
      show: (view, message) => {
        const { title, body } = describe(view, message, (id) => directory.get(id), live.current.t);
        let shown: Notification;
        try {
          // `tag`: a newer message of the same conversation replaces the older notification.
          shown = new Notification(title, { body, tag: view.id });
        } catch {
          return;
        }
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
      notifier.current = null;
    };
  }, [client, directory, router]);

  useEffect(() => {
    notifier.current?.update(conversations);
  }, [client, conversations]);
}
