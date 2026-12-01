import { isYankiApiError } from '@yanki/core';
import type { MessageView } from '@yanki/core';
import { useEffect, useState } from 'react';
import { useChatClient, useUserName } from '../../data/index.ts';
import {
  Avatar,
  Button,
  cx,
  Dialog,
  DialogClose,
  Spinner,
  useFormatters,
  useT,
} from '../../ui/index.ts';
import { reactionMessages } from './messages.ts';
import { reactionPickerMessages } from './picker/messages.ts';

/** Names per page of the detail read (the server takes 1–200). */
const PAGE = 100;

/** The last answer of the detail read, for the ask `key` (`<emoji>#<n>`). */
interface Result {
  readonly key: string;
  readonly emoji: string;
  readonly state: 'ready' | 'failed' | 'busy' | 'gone';
  /** Everyone read so far for this emoji. */
  readonly userIds: readonly string[];
  /** `ready`: the next page's cursor; otherwise the cursor of the page that failed. */
  readonly cursor?: string | undefined;
}

/**
 * Who reacted (loads when first opened): the emoji of the message's summary as a row of choices,
 * and for the chosen one the full list of the people who reacted with it, read from the detail
 * endpoint page by page ("Reaksiyon (T3)", its own rate budget). Names come from the directory.
 */
export default function ReactionDetailDialog({
  conversationId,
  view,
  open,
  onOpenChange,
}: {
  readonly conversationId: string;
  readonly view: MessageView;
  readonly open: boolean;
  readonly onOpenChange: (open: boolean) => void;
}) {
  const t = useT(reactionPickerMessages);
  const tChip = useT(reactionMessages);
  const format = useFormatters();
  const client = useChatClient();
  const groups = view.displayReactions;
  const [chosen, setChosen] = useState(groups.at(0)?.emoji ?? '');
  const emoji = groups.some((group) => group.emoji === chosen)
    ? chosen
    : (groups.at(0)?.emoji ?? '');
  // The page asked for: its cursor (absent: the first) and a count that makes a retry a new ask.
  const [ask, setAsk] = useState<{ readonly cursor?: string | undefined; readonly n: number }>({
    n: 0,
  });
  const [result, setResult] = useState<Result>();
  const messageId = view.id;
  const key = `${emoji}#${String(ask.n)}`;

  // The first page of the chosen emoji, and the next page when asked for (`ask`, its cursor).
  useEffect(() => {
    if (messageId === undefined || emoji === '') return undefined;
    let live = true;
    const { cursor } = ask;
    client.api
      .reactionUsers(conversationId, messageId, emoji, {
        limit: PAGE,
        ...(cursor === undefined ? {} : { cursor }),
      })
      .then(
        (page) => {
          if (!live) return;
          setResult((previous) => {
            const before =
              previous?.emoji === emoji && cursor !== undefined ? previous.userIds : [];
            return {
              key,
              emoji,
              state: 'ready',
              userIds: [...before, ...page.userIds.filter((id) => !before.includes(id))],
              cursor: page.nextCursor,
            };
          });
        },
        (error: unknown) => {
          if (!live) return;
          const state =
            isYankiApiError(error) && error.status === 429
              ? 'busy'
              : isYankiApiError(error) && error.status === 404
                ? 'gone'
                : 'failed';
          setResult((previous) => ({
            key,
            emoji,
            state,
            userIds: previous?.emoji === emoji ? previous.userIds : [],
            cursor,
          }));
        },
      );
    return () => {
      live = false;
    };
  }, [client, conversationId, messageId, emoji, ask, key]);

  const userIds = result?.emoji === emoji ? result.userIds : [];
  const current = result?.key === key ? result : undefined;
  return (
    <Dialog
      open={open}
      onOpenChange={onOpenChange}
      title={t('detailTitle')}
      size="md"
      footer={
        <DialogClose>
          <Button variant="ghost">{t('close')}</Button>
        </DialogClose>
      }
    >
      <div className="flex flex-col gap-3">
        <div role="group" aria-label={t('detailChoose')} className="flex flex-wrap gap-1">
          {groups.map((group) => (
            <button
              key={group.emoji}
              type="button"
              aria-pressed={group.emoji === emoji}
              aria-label={tChip('chipLabel', { emoji: group.emoji, count: group.count })}
              className={cx(
                'inline-flex h-(--yk-size-control-sm) items-center gap-1 rounded-full border px-2 text-sm',
                group.emoji === emoji
                  ? 'border-accent bg-selected text-accent-fg'
                  : 'border-line bg-surface enabled:hover:bg-hover',
              )}
              onClick={() => {
                setChosen(group.emoji);
                setAsk({ n: ask.n + 1 });
              }}
            >
              <span aria-hidden>{group.emoji}</span>
              <span aria-hidden>{format.number(group.count, 'integer')}</span>
            </button>
          ))}
        </div>
        <ul
          aria-label={t('detailListLabel', { emoji })}
          aria-busy={current === undefined}
          className="flex flex-col gap-1"
        >
          {userIds.map((userId) => (
            <Person key={userId} userId={userId} />
          ))}
        </ul>
        {current === undefined ? (
          <Spinner size="sm" label={t('detailLoading')} />
        ) : current.state === 'ready' ? (
          current.userIds.length === 0 ? (
            <p className="text-sm text-fg-muted">{t('detailEmpty')}</p>
          ) : current.cursor === undefined ? null : (
            <Button
              size="sm"
              variant="secondary"
              onClick={() => {
                setAsk({ cursor: current.cursor, n: ask.n + 1 });
              }}
            >
              {t('detailMore')}
            </Button>
          )
        ) : (
          <div role="alert" className="flex flex-wrap items-center gap-2 text-sm text-fg-muted">
            <span>
              {t(
                current.state === 'busy'
                  ? 'detailBusy'
                  : current.state === 'gone'
                    ? 'detailGone'
                    : 'detailFailed',
              )}
            </span>
            {current.state === 'gone' ? null : (
              <Button
                size="sm"
                variant="secondary"
                onClick={() => {
                  // The page that failed, asked again.
                  setAsk({ cursor: current.cursor, n: ask.n + 1 });
                }}
              >
                {t('detailRetry')}
              </Button>
            )}
          </div>
        )}
      </div>
    </Dialog>
  );
}

function Person({ userId }: { readonly userId: string }) {
  const name = useUserName(userId);
  return (
    <li className="flex items-center gap-2 text-md">
      <Avatar name={name} size="sm" />
      <span className="truncate">{name}</span>
    </li>
  );
}
