import { Link } from '@tanstack/react-router';
import type { ActivityView } from '@yanki/core';
import { AtSign, Bell, Megaphone, MessageSquareReply } from 'lucide-react';
import { memo, useMemo, useState } from 'react';
import type { KeyboardEvent } from 'react';
import {
  useActivity,
  useChatClient,
  useConversation,
  useConversationName,
  useDirectoryCache,
  useM3Gate,
  useSelfId,
  useUserName,
} from '../../data/index.ts';
import type { ListItemProps } from '../../ui/index.ts';
import { SectionLayout } from '../../shell/SectionLayout.tsx';
import { textMessages } from '../../text/messages.ts';
import { fileLine, plainText } from '../../text/plainText.ts';
import {
  Banner,
  Button,
  cx,
  Spinner,
  useFormatters,
  useListNavigation,
  useT,
} from '../../ui/index.ts';
import { activityMessages } from './messages.ts';

/** Characters of a message's line in an item. */
const PREVIEW_LENGTH = 140;

/**
 * The Activity section (K3's rail; docs/m3-plan.md P19 (h); loads when first opened): what the
 * engine noted for the user on this device, newest first: mentions by name, everyone mentions
 * where the notification level allows them, replies in threads the user started or replied in.
 * A click (or Enter) opens the message in its conversation through the timeline's one entry point
 * (`/chat/<id>?seq=`), a reply with its thread. Built from the messages the device holds (no
 * server feed in M3): it may miss an old reply in a conversation never opened here.
 */
export function ActivityPage() {
  const t = useT(activityMessages);
  return (
    <SectionLayout
      listLabel={t('listLabel')}
      list={<ActivityList />}
      main={
        <div className="flex h-full flex-col items-center justify-center gap-3 p-6 text-fg-muted">
          <Bell aria-hidden className="size-(--yk-size-control-lg)" />
          <p className="text-md">{t('choose')}</p>
        </div>
      }
    />
  );
}

function ActivityList() {
  const t = useT(activityMessages);
  const closed = useM3Gate() === 'closed';
  const activity = useActivity();
  const self = useSelfId();
  // An item whose message is deleted (or whose delete waits in the queue) is not listed (P20 (gm)),
  // nor a mention whose message no longer mentions the user or everyone (P20 (hc) (3)): the
  // engine's log keeps them, the list leaves them out.
  const items = useMemo(
    () => activity.items.filter((view) => isShown(view, self)),
    [activity.items, self],
  );
  const [activeKey, setActiveKey] = useState<string>();
  const found =
    activeKey === undefined ? -1 : items.findIndex((view) => view.item.messageId === activeKey);
  const activeIndex = found < 0 ? 0 : found;
  const navigation = useListNavigation({
    count: items.length,
    activeIndex,
    onActiveIndexChange: (index) => {
      setActiveKey(items.at(index)?.item.messageId);
    },
  });
  const listProps = navigation.getListProps();

  return (
    <div className="flex h-full flex-col">
      <div className="flex h-12 shrink-0 items-center px-3">
        <h2 className="min-w-0 flex-1 truncate text-lg font-semibold">{t('title')}</h2>
      </div>
      {!closed ? null : (
        <div className="px-3 pb-2">
          <Banner tone="info">{t('unavailable')}</Banner>
        </div>
      )}
      {!activity.loaded ? (
        <Spinner size="sm" label={t('loading')} className="m-4" />
      ) : items.length === 0 && !activity.hasMore ? (
        <p className="p-4 text-sm text-fg-muted">{t('empty')}</p>
      ) : (
        <div className="min-h-0 flex-1 overflow-y-auto">
          <ul
            aria-label={t('listLabel')}
            ref={(element) => listProps.ref(element)}
            onFocus={(event) => {
              listProps.onFocus(event);
            }}
            className="flex flex-col gap-0.5 px-1.5 pb-2"
          >
            {items.map((view, index) => (
              <ActivityRow
                key={view.item.messageId}
                view={view}
                itemProps={navigation.getItemProps(index)}
                onKeyDown={navigation.onKeyDown}
              />
            ))}
          </ul>
          {activity.hasMore ? (
            <div className="flex justify-center p-2">
              <Button size="sm" variant="ghost" onClick={activity.loadMore}>
                {t('more')}
              </Button>
            </div>
          ) : null}
        </div>
      )}
    </div>
  );
}

/**
 * Whether an item is listed: its message is not deleted, no delete of it waits, and a mention's
 * message (as shown, an own edit in the queue included) still mentions the user or everyone. A
 * message not held is listed; a reply to the user's message is not a mention.
 */
function isShown(view: ActivityView, self: string | null): boolean {
  const message = view.message;
  if (message?.stored === undefined) return true;
  if (message.stored.deletedAt !== undefined || message.pending.includes('delete')) return false;
  if (view.item.kind === 'threadReply') return true;
  const mentions = message.displayMentions;
  return (
    mentions?.everyone === true || (self !== null && mentions?.userIds.includes(self) === true)
  );
}

const ICONS = { mention: AtSign, everyone: Megaphone, threadReply: MessageSquareReply } as const;

/**
 * One item: who and where, the message's line as it is now (edited), when; bold while the
 * message is above the conversation's read cursor, or while it carries the "passed unseen" mark
 * (P20 (hc): this device read past the reply before the thread panel drew it; opening the item
 * removes the mark). Re-renders only when its item, its message or its conversation's row changes.
 */
const ActivityRow = memo(function ActivityRow({
  view,
  itemProps,
  onKeyDown,
}: {
  readonly view: ActivityView;
  readonly itemProps: ListItemProps;
  readonly onKeyDown: (event: KeyboardEvent<HTMLElement>) => void;
}) {
  const t = useT(activityMessages);
  const words = useT(textMessages);
  const format = useFormatters();
  const directory = useDirectoryCache();
  const client = useChatClient();
  const { item, message } = view;
  const conversation = useConversation(item.conversationId);
  const where = useConversationName(conversation);
  const who = useUserName(item.senderId);
  const unread =
    item.unseen === true || (conversation !== undefined && item.seq > conversation.lastReadSeq);
  const Icon = ICONS[item.kind];
  const title =
    item.kind === 'mention'
      ? t('mentioned', { name: who, where })
      : item.kind === 'everyone'
        ? t('everyone', { name: who, where })
        : t('replied', { name: who, where });
  const stored = message?.stored;
  const text =
    message === undefined || stored === undefined
      ? undefined
      : plainText(
          message.displayBody,
          message.displayMentions,
          {
            user: (userId) => directory.get(userId)?.displayName ?? t('someone'),
            everyone: words('everyone'),
          },
          PREVIEW_LENGTH,
        );
  // A file message names its files before its caption (M4).
  const line =
    text === undefined
      ? t('notHeld')
      : message?.attachments === undefined
        ? text
        : fileLine(words, message.attachments, text);
  return (
    <li>
      <Link
        {...itemProps}
        to="/chat/$conversationId"
        params={{ conversationId: item.conversationId }}
        search={{
          seq: item.seq.toString(),
          ...(item.parentId === undefined ? {} : { thread: item.parentId }),
        }}
        onKeyDown={onKeyDown}
        onClick={() => {
          client.noteRepliesSeen([item.messageId]);
        }}
        className="flex gap-3 rounded-md px-2 py-2 text-fg outline-none focus-inset hover:bg-hover focus-visible:outline-solid"
      >
        <span className="flex shrink-0 pt-0.5 text-accent-fg [&_svg]:size-(--yk-size-icon-md)">
          <Icon aria-hidden />
        </span>
        <span className="flex min-w-0 flex-1 flex-col">
          <span className="flex items-baseline gap-2">
            <span className={cx('min-w-0 flex-1 truncate text-sm', unread && 'font-semibold')}>
              {title}
            </span>
            <time
              dateTime={new Date(item.createdAt).toISOString()}
              className="shrink-0 text-xs text-fg-muted"
            >
              {format.dateTime(item.createdAt)}
            </time>
          </span>
          <span className="truncate text-sm text-fg-muted">{line}</span>
          {unread ? <span className="sr-only">{t('unread')}</span> : null}
        </span>
      </Link>
    </li>
  );
});
