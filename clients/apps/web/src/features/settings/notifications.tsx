// The browser tab's message notifications (P20 (bk)): a lazy part, out of the first load, drawn by
// the tab's notifier (`TabNotifier.tsx`) in the page's first idle period with the starting point it
// took at the first render.
import type { ChatState, ConversationView, StoredAttachment, StoredMessage } from '@yanki/core';
import { useChatSelector } from '@yanki/hooks';
import type { Translate } from '@yanki/i18n';
import { brand } from '@yanki/tokens';
import { useEffect, useRef } from 'react';
import {
  nameWithTeam,
  useChatClient,
  useDirectoryCache,
  usePageReadable,
} from '../../data/index.ts';
import type { DirectoryLookup } from '../../data/index.ts';
import { desktopNotify } from '../../platform/desktop.ts';
import { registerNotifyPolicy } from '../../platform/notifyPolicy.ts';
import { textMessages } from '../../text/messages.ts';
import type { fileLine, plainText } from '../../text/plainText.ts';
import { messageOptions } from '../../sw/shared.ts';
import { useT } from '../../ui/index.ts';
import type settingsCatalog from './i18n.tr.ts';
import { settingsMessages } from './messages.ts';
import { MessageNotifier } from './notifier.ts';
import { getNotifyPrefs, notificationsAllowed } from './notifyPrefs.ts';
import type { NotifyContent } from './notifyPrefs.ts';
import { pagePush, useWebPush } from './push/usePush.ts';

type T = Translate<typeof settingsCatalog>;

// The person's choice, for the calls' ring and missed call (M5, `features/calls`): registered when
// this part loads (the tab's first idle period).
registerNotifyPolicy({
  allowed: notificationsAllowed,
  content: (userId) => getNotifyPrefs(userId).content,
});

const allConversations = (state: ChatState): readonly ConversationView[] => state.conversations;

/**
 * The one-line forms of a message (`text/plainText.ts`, which the first load holds): given by the
 * tab notifier, so this lazy part does not import the text parser (built while that split it out
 * of the first load; since m5-web-diet it no longer does and the bridge is harmless, README
 * "İlk yük").
 */
export interface TextLines {
  readonly plainText: typeof plainText;
  readonly fileLine: typeof fileLine;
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
  /** The one-line form of a body (`plainText`). */
  plain: TextLines['plainText'],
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
  const caption = plain(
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

export interface MessageNotificationsProps {
  /**
   * What the device held at the tab notifier's first render (per client): the notifier's starting
   * point, so what arrived before this part's code is announced and the catch-up is not.
   */
  readonly baseline: readonly ConversationView[];
  /** Keeps a shown notification, so a sign-out can close it (`closeShownNotifications`). */
  readonly track: (notification: Notification) => void;
  /**
   * The conversation open on the screen (the route's), and how a clicked notification opens one:
   * given by the tab notifier, so this part imports nothing of the router (built while a lazy
   * import of a first-load module split the first load; since m5-web-diet it no longer does and
   * the bridge is harmless, README "İlk yük").
   */
  readonly open: string | undefined;
  readonly openConversation: (conversationId: string) => void;
  readonly lines: TextLines;
}

/** Draws nothing; shows a notification for the messages that deserve one (`MessageNotifier`). */
export function MessageNotifications({
  baseline,
  track,
  open,
  openConversation,
  lines,
}: MessageNotificationsProps): null {
  useMessageNotifications(baseline, track, open, openConversation, lines);
  // Web push (M5, T15 d) rides on this part: loaded in the same idle period, never in the first load.
  useWebPush(useChatClient(), openConversation);
  return null;
}

function useMessageNotifications(
  baseline: readonly ConversationView[],
  track: (notification: Notification) => void,
  open: string | undefined,
  openConversation: (conversationId: string) => void,
  lines: TextLines,
): void {
  const client = useChatClient();
  const directory = useDirectoryCache();
  const t = useT(settingsMessages);
  const words = useT(textMessages);
  const everyone = words('everyone');
  const readable = usePageReadable();
  const conversations = useChatSelector(allConversations);

  // What the notifier reads at the moment it decides, not when it was made.
  const live = useRef({ readable, open, t, everyone, words });
  useEffect(() => {
    live.current = { readable, open, t, everyone, words };
  }, [readable, open, t, everyone, words]);

  // One notifier per running client (a new session is a new client with its own baseline). It
  // lives in effects only: it reads refs when it decides, never while rendering.
  const notifier = useRef<MessageNotifier | null>(null);
  // The page's own notification of each conversation, closed once its message is read (below). One
  // shown through the worker's registration or by the shell stays until it is clicked or replaced.
  const unread = useRef(new Map<string, { seq: bigint; shown: Notification }>());
  const started = useRef<readonly ConversationView[] | null>(null);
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
          lines.plainText,
          team,
          (files, caption) => lines.fileLine(live.current.words, files, caption),
        );
        if (desktopNotify(view.id, title, body, view.id)) return;
        // While web push is on, through the worker's registration: a push's notification for the
        // same conversation then replaces this one instead of standing beside it (a page's and a
        // worker's notifications are kept apart by the browser). Its click is the worker's: the
        // tab comes forward and opens the conversation (`sw/handlers.ts`).
        const registration = pagePush().activeRegistration();
        if (registration !== null) {
          void registration
            .getNotifications({ tag: view.id })
            .catch(() => [])
            .then((open) => {
              // Push went off meanwhile (a sign-out closes what is shown): nothing after it.
              if (pagePush().activeRegistration() !== registration) return undefined;
              return registration.showNotification(
                title,
                messageOptions(view.id, message.id, body, open),
              );
            })
            .catch(() => undefined);
          return;
        }
        let shown: Notification;
        try {
          shown = new Notification(title, messageOptions(view.id, message.id, body));
        } catch {
          return;
        }
        track(shown);
        unread.current.set(view.id, { seq: message.seq, shown });
        shown.onclick = () => {
          window.focus();
          shown.close();
          openConversation(view.id);
        };
      },
    });
    // The starting point first (the tab notifier took it at its first render), then the store as
    // it is now (the effect below). A notifier made again for the same client starts from now:
    // what the one before it saw is not announced twice.
    notifier.current.update(
      started.current === baseline ? client.store.getState().conversations : baseline,
    );
    started.current = baseline;
    return () => {
      notifier.current?.dispose();
      notifier.current = null;
    };
  }, [client, directory, openConversation, lines, baseline, track]);

  useEffect(() => {
    notifier.current?.update(conversations);
    for (const { id, lastReadSeq } of conversations) {
      const open = unread.current.get(id);
      if (open === undefined || lastReadSeq < open.seq) continue;
      open.shown.close();
      unread.current.delete(id);
    }
  }, [client, conversations]);
}
