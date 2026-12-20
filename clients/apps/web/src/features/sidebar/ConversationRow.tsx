import { Link } from '@tanstack/react-router';
import type { ConversationView, MessageView } from '@yanki/core';
import { AtSign, BellOff } from 'lucide-react';
import { memo, useEffect, useState } from 'react';
import type { KeyboardEvent } from 'react';
import {
  ConversationTitleText,
  NamePlaceholder,
  useConnectionState,
  useConversation,
  useConversationName,
  useConversationTitle,
  useDirectoryCache,
  useDirectoryUser,
  useLastMessage,
  usePresence,
  usePresenceInterest,
  useSelfId,
  useUserName,
} from '../../data/index.ts';
import type { ListItemProps } from '../../ui/index.ts';
import { Avatar, Badge, cx, useFormatters, useT } from '../../ui/index.ts';
import { ConversationMenu } from './ConversationMenu.tsx';
import { useDayStart } from '../../platform/day.ts';
import { listTime } from './day.ts';
import { sidebarMessages } from './messages.ts';
import { CALL_KIND, callLine } from '../../text/callLine.ts';
import { fileLine, plainText } from '../../text/plainText.ts';
import type { MentionNames } from '../../text/plainText.ts';
import { textMessages } from '../../text/messages.ts';

/** Code points of a body the row's last line carries at most (the row truncates visually too). */
const PREVIEW_LENGTH = 140;

/**
 * One row of the conversation list. The row itself is thin: the link with the list's keyboard
 * props (which change with the row's position) around {@link RowBody} and {@link RowMenu}, which
 * depend on the conversation id only. A message in another conversation, or this row moving up
 * the list, does not draw the row's content again; a change of this conversation does.
 */
export function ConversationRow({
  id,
  active,
  itemProps,
  onKeyDown,
}: {
  readonly id: string;
  readonly active: boolean;
  readonly itemProps: ListItemProps;
  /** The list's arrow keys (`useListNavigation`), on the link that has the focus. */
  readonly onKeyDown: (event: KeyboardEvent<HTMLElement>) => void;
}) {
  return (
    <div className="group relative flex items-center">
      <Link
        to="/chat/$conversationId"
        params={{ conversationId: id }}
        {...itemProps}
        onKeyDown={onKeyDown}
        className="focus-inset flex min-w-0 flex-1 items-center gap-3 rounded-md px-3 py-2 pe-10 text-fg hover:bg-hover data-[status=active]:selected-row"
      >
        <RowBody id={id} />
      </Link>
      <div className="absolute end-1.5 top-1/2 -translate-y-1/2">
        <RowMenu id={id} tabIndex={active ? 0 : -1} />
      </div>
    </div>
  );
}

const RowMenu = memo(function RowMenu({
  id,
  tabIndex,
}: {
  readonly id: string;
  readonly tabIndex: number;
}) {
  const view = useConversation(id);
  const name = useConversationName(view);
  return (
    <ConversationMenu
      conversationId={id}
      name={name}
      group={view?.type === 'group'}
      muted={view?.muted === true}
      notifyLevel={view?.notifyLevel ?? 'all'}
      tabIndex={tabIndex}
    />
  );
});

/** The drawn content of a row; re-renders only when its own conversation's view changes. */
export const RowBody = memo(function RowBody({ id }: { readonly id: string }) {
  const t = useT(sidebarMessages);
  const format = useFormatters();
  const today = useDayStart();
  const view = useConversation(id);
  // A channel carries its team's name after its own (P20 (fz)); only this row's team name is
  // selected, so another team's change does not draw the row.
  const title = useConversationTitle(view);
  const name = title.name;
  const peer = view?.type === 'dm' ? view.dmPeerId : undefined;
  // The other person's name not answered yet, or the conversation's kind not known yet (no
  // `/sync` row): a placeholder, not a word that reads like a name.
  const peerUser = useDirectoryUser(peer);
  const namePending =
    (peer !== undefined && peerUser === undefined) ||
    (view !== undefined && view.type === undefined);
  usePresenceInterest(peer === undefined ? [] : [peer]);
  const online = usePresence(peer ?? '');
  const unread = view === undefined ? 0 : Number(view.unread);
  const muted = view?.muted === true;
  const mentions = view?.mentionCount ?? 0;
  const hasUnread = unread > 0;
  return (
    <>
      <Avatar
        name={namePending ? '' : name}
        size="md"
        {...(peer === undefined || online === undefined
          ? {}
          : { presence: online ? ('online' as const) : ('offline' as const) })}
      />
      <span className="flex min-w-0 flex-1 flex-col">
        <span className="flex items-baseline gap-2">
          <span className={cx('min-w-0 flex-1 truncate', hasUnread && 'font-semibold')}>
            {namePending ? <NamePlaceholder /> : <ConversationTitleText title={title} />}
          </span>
          {view?.lastMessageAt === undefined ? null : (
            <span className={cx('shrink-0 text-xs', hasUnread ? 'text-fg' : 'text-fg-muted')}>
              {listTime(view.lastMessageAt, today, format, t('yesterday'))}
            </span>
          )}
        </span>
        <span className="flex items-center gap-1.5">
          <span
            className={cx(
              'min-w-0 flex-1 truncate text-sm',
              hasUnread && !muted ? 'text-fg' : 'text-fg-muted',
            )}
          >
            {view === undefined ? null : <Preview view={view} />}
          </span>
          {muted ? (
            <span className="flex shrink-0 text-fg-muted [&_svg]:size-(--yk-size-icon-sm)">
              <BellOff aria-hidden />
              <span className="sr-only">{t('muted')}</span>
            </span>
          ) : null}
          {mentions > 0 || view?.everyoneMention === true ? (
            <span className="flex shrink-0 text-accent-fg [&_svg]:size-(--yk-size-icon-sm)">
              <AtSign aria-hidden />
              <span className="sr-only">{t(mentions > 0 ? 'mentioned' : 'everyoneMentioned')}</span>
            </span>
          ) : null}
          {hasUnread ? (
            <Badge
              count={unread}
              label={t('unread', { count: unread })}
              tone={muted ? 'neutral' : 'accent'}
            />
          ) : null}
        </span>
      </span>
    </>
  );
});

/**
 * The last message's short form: an own pending or failed send of the main timeline first (named
 * as its bubble names it: queued while the connection is not open, on its way while it is), then
 * the newest message of the main timeline held, as its view shows it (an own edit or delete still
 * in the queue shows at once; thread replies are not the conversation's last line, like they are
 * not counted as unread).
 */
function Preview({ view }: { readonly view: ConversationView }) {
  const t = useT(sidebarMessages);
  const words = useT(textMessages);
  const directory = useDirectoryCache();
  const last = useLastMessage(view.id);
  const pending = view.outbox.filter((entry) => entry.parentId === undefined).at(-1);
  useMentionedUsers((pending === undefined ? last?.displayMentions : pending.mentions)?.userIds);
  const names: MentionNames = {
    user: (userId) => {
      const user = directory.get(userId);
      // An ellipsis while the name is on its way; a word only for a user the server does not know.
      return user === undefined ? t('mentionPending') : (user?.displayName ?? t('mentionUnknown'));
    },
    everyone: words('everyone'),
  };
  if (pending !== undefined) {
    const caption = plainText(pending.body, pending.mentions, names, PREVIEW_LENGTH);
    const text =
      pending.attachments === undefined ? caption : fileLine(words, pending.attachments, caption);
    return pending.state === 'failed' ? (
      <>{t('previewFailed', { text })}</>
    ) : (
      <Queued text={text} />
    );
  }
  if (last?.stored === undefined)
    return view.lastMessageAt === undefined ? <>{t('previewNone')}</> : null;
  // A kind not known yet (no `/sync` row): the text alone, as for a direct conversation; a
  // group's sender comes in front when the row arrives.
  return (
    <LastMessage view={last} group={view.type !== undefined && view.type !== 'dm'} names={names} />
  );
}

/**
 * An own send not stored yet, named as its bubble names it: "queued" while the connection is not
 * open, "sending" while it is (only a row with such a send follows the connection state).
 */
function Queued({ text }: { readonly text: string }) {
  const t = useT(sidebarMessages);
  const online = useConnectionState() === 'online';
  return <>{t(online ? 'previewPending' : 'previewQueued', { text })}</>;
}

function LastMessage({
  view,
  group,
  names,
}: {
  readonly view: MessageView;
  readonly group: boolean;
  readonly names: MentionNames;
}) {
  const t = useT(sidebarMessages);
  const words = useT(textMessages);
  const format = useFormatters();
  const self = useSelfId();
  const message = view.stored;
  const sender = useUserName(group ? message?.senderId : undefined);
  const senderPending = useDirectoryUser(group ? message?.senderId : undefined) === undefined;
  if (message === undefined) return null;
  if (message.deletedAt !== undefined || view.pending.includes('delete'))
    return <>{t('previewDeleted')}</>;
  // A call card (M5) is its own line, with no sender in front: it tells about the call.
  if (message.kind === CALL_KIND) return <>{callLine(words, format.locale, message.call)}</>;
  // A file message (M4) is the only kind with files.
  const files = view.attachments;
  if (message.kind !== undefined && message.kind !== 0 && files === undefined)
    return <>{t('previewUnknown')}</>;
  const caption = plainText(view.displayBody, view.displayMentions, names, PREVIEW_LENGTH);
  const text = files === undefined ? caption : fileLine(words, files, caption);
  if (message.senderId === self) return <>{t('previewYou', { text })}</>;
  // The sender's name not answered yet: the text alone, the name comes in front when it arrives.
  return <>{group && !senderPending ? t('previewSender', { name: sender, text }) : text}</>;
}

/**
 * The users the last line mentions: asked for, and the row drawn again when one of them is
 * answered (the line is a string, so it reads the cache directly).
 */
function useMentionedUsers(userIds: readonly string[] | undefined): void {
  const directory = useDirectoryCache();
  const key = userIds === undefined ? '' : userIds.join(',');
  const [, setAnswered] = useState(0);
  useEffect(() => {
    if (key === '') return undefined;
    const ids = key.split(',');
    directory.request(ids);
    const offs = ids.map((id) =>
      directory.subscribe(id, () => {
        setAnswered((count) => count + 1);
      }),
    );
    return () => {
      for (const off of offs) off();
    };
  }, [directory, key]);
}
