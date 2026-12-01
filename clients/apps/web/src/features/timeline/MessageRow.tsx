import { AlertCircle, Check, Clock } from 'lucide-react';
import { createContext, memo, use, useId } from 'react';
import type { ListItemProps } from '../../ui/index.ts';
import { Avatar, Button, cx, useFormatters, useT } from '../../ui/index.ts';
import { NamePlaceholder, useChatClient, useDirectoryUser, useUserName } from '../../data/index.ts';
import type { TimelineEntry } from '../../data/index.ts';
import { Body } from './Body.tsx';
import { timelineMessages } from './messages.ts';
import { continuesGroup, dayOf, isKnownKind, rowFacts, startsDay } from './rows.ts';

/**
 * The keyboard movement of the timeline (the kit's `useListNavigation`), handed to the rows. Its
 * value changes only when the active row moves, so a new message re-renders no other row.
 */
export const RowNavigation = createContext<{
  readonly getItemProps: (index: number) => ListItemProps;
  readonly activeIndex: number;
} | null>(null);

export interface MessageRowProps {
  readonly entry: TimelineEntry;
  /** The entry above it (day separator and grouping). */
  readonly previous: TimelineEntry | undefined;
  /** Position in the timeline window (the keyboard movement's index). */
  readonly index: number;
  readonly self: string | null;
  /** The first unread message: the "new messages" divider goes above it. */
  readonly firstUnread: boolean;
  /** The target of a jump to a `seq`. */
  readonly highlighted: boolean;
  /** A pending send while the connection is down (only pending rows get `true`). */
  readonly offline: boolean;
}

/**
 * One row of the timeline: optional day separator and unread divider, then the message. Memoized:
 * an entry keeps its object while its message is unchanged (the data layer's contract), so a new
 * message renders its own row and the row below it changes nothing above.
 */
export const MessageRow = memo(function MessageRow({
  entry,
  previous,
  index,
  self,
  firstUnread,
  highlighted,
  offline,
}: MessageRowProps) {
  const t = useT(timelineMessages);
  const format = useFormatters();
  const navigation = use(RowNavigation);
  const labelId = useId();
  const bodyId = useId();
  const row = rowFacts(entry, self);
  const above = previous === undefined ? undefined : rowFacts(previous, self);
  const continued = continuesGroup(row, above);
  const name = useUserName(row.senderId === '' ? undefined : row.senderId);
  // The sender's name not answered yet: drawn as a placeholder (the row's label says it loads).
  const namePending =
    useDirectoryUser(row.senderId === '' ? undefined : row.senderId) === undefined;
  const itemProps = navigation?.getItemProps(index);
  const time = row.at > 0 ? format.time(row.at) : '';
  return (
    <div
      // Padding, never margin, at the row's edges: the list measures the row's box, and a margin
      // would collapse out of it (Spike C §6).
      className={cx('px-4 pb-0.5', continued ? '' : 'pt-2')}
      data-row={entry.key}
      {...(row.seq === undefined ? {} : { 'data-seq': row.seq.toString() })}
    >
      {startsDay(row, above) ? <DaySeparator at={row.at} /> : null}
      {firstUnread ? <UnreadDivider /> : null}
      <article
        {...itemProps}
        aria-labelledby={labelId}
        aria-describedby={bodyId}
        className={cx(
          'group relative flex gap-3 rounded-md px-2 py-0.5 outline-none focus-inset focus-visible:outline-solid hover:bg-hover',
          highlighted ? 'bg-selected' : '',
        )}
      >
        <span id={labelId} className="sr-only">
          {t('messageFrom', { name, time })}
        </span>
        <div className="flex w-(--yk-size-avatar-md) shrink-0 justify-center">
          {continued ? (
            <time
              aria-hidden
              className="invisible pt-0.5 text-xs text-fg-muted group-hover:visible group-focus-within:visible"
            >
              {time}
            </time>
          ) : (
            <Avatar name={namePending ? '' : name} size="md" />
          )}
        </div>
        <div className="min-w-0 flex-1">
          {continued ? null : (
            <div aria-hidden className="flex items-baseline gap-2">
              <span className="truncate text-sm font-semibold">
                {namePending ? <NamePlaceholder /> : name}
              </span>
              {row.at > 0 ? (
                <time
                  dateTime={new Date(row.at).toISOString()}
                  title={format.dateTime(row.at)}
                  className="text-xs text-fg-muted"
                >
                  {time}
                </time>
              ) : null}
            </div>
          )}
          <div id={bodyId}>
            <RowContent entry={entry} offline={offline} />
          </div>
        </div>
        {/* The row's action area: the reactions, thread and edit controls of the next wave. */}
        <div data-row-actions className="shrink-0" />
      </article>
    </div>
  );
});

function RowContent({ entry, offline }: { entry: TimelineEntry; offline: boolean }) {
  const t = useT(timelineMessages);
  if (entry.kind === 'pending') {
    const { entry: send } = entry;
    return (
      <>
        <div className="text-fg-muted">
          <Body body={send.body} mentions={send.mentions} />
        </div>
        {send.state === 'failed' ? (
          <FailedSend clientMsgId={send.clientMsgId} error={send.error} />
        ) : (
          <p className="flex items-center gap-1 text-xs text-fg-muted">
            <Clock aria-hidden className="size-(--yk-size-icon-sm)" />
            {t(offline ? 'pendingOffline' : 'pending')}
          </p>
        )}
      </>
    );
  }
  // The view: an own edit or delete still in the queue shows at once (the pending layer).
  const { message, view, own } = entry;
  if (message.deletedAt !== undefined || view.pending.includes('delete'))
    return (
      <p className="text-sm text-fg-muted italic">
        {t(message.deletedByModerator === true ? 'deletedByModerator' : 'deleted')}
      </p>
    );
  if (!isKnownKind(message.kind))
    return <p className="text-sm text-fg-muted italic">{t('unsupportedKind')}</p>;
  return (
    <>
      <Body body={view.displayBody} mentions={view.displayMentions} />
      {message.editedAt !== undefined || own ? (
        <p className="flex items-center gap-1 text-xs text-fg-muted">
          {message.editedAt === undefined ? null : <span>{t('edited')}</span>}
          {own ? (
            <span className="inline-flex items-center gap-1">
              <Check aria-hidden className="size-(--yk-size-icon-sm)" />
              <span className="sr-only">{t('sent')}</span>
            </span>
          ) : null}
        </p>
      ) : null}
    </>
  );
}

function FailedSend({ clientMsgId, error }: { clientMsgId: string; error: string | undefined }) {
  const t = useT(timelineMessages);
  const client = useChatClient();
  return (
    <div className="mt-1 flex flex-wrap items-center gap-2 text-xs text-danger-fg">
      <AlertCircle aria-hidden className="size-(--yk-size-icon-sm)" />
      <span>{t('failedReason', { reason: t(reasonKey(error)) })}</span>
      <Button
        size="sm"
        variant="secondary"
        onClick={() => {
          void client.retrySend(clientMsgId);
        }}
      >
        {t('retry')}
      </Button>
      <Button
        size="sm"
        variant="ghost"
        onClick={() => {
          void client.discardSend(clientMsgId);
        }}
      >
        {t('discard')}
      </Button>
    </div>
  );
}

type ReasonKey = 'errorTooLong' | 'errorForbidden' | 'errorNotFound' | 'errorRateLimited';

/** The send errors a user can act on; any other code is "the server did not accept it". */
const REASONS = new Map<string, ReasonKey>([
  ['ERROR_CODE_LIMIT_EXCEEDED', 'errorTooLong'],
  ['ERROR_CODE_FORBIDDEN', 'errorForbidden'],
  ['ERROR_CODE_NOT_FOUND', 'errorNotFound'],
  ['ERROR_CODE_RATE_LIMITED', 'errorRateLimited'],
]);

function reasonKey(error: string | undefined): ReasonKey | 'errorOther' {
  return (error === undefined ? undefined : REASONS.get(error)) ?? 'errorOther';
}

/** Today and yesterday as `dayOf` values (read at render: a label may lag a midnight). */
function recentDays(): { readonly today: number; readonly yesterday: number } {
  const now = Date.now();
  return { today: dayOf(now), yesterday: dayOf(now - 24 * 60 * 60 * 1000) };
}

function DaySeparator({ at }: { at: number }) {
  const t = useT(timelineMessages);
  const format = useFormatters();
  const { today, yesterday } = recentDays();
  const day = dayOf(at);
  const label =
    day === today ? t('today') : day === yesterday ? t('yesterday') : format.date(at, 'full');
  return (
    <div role="separator" aria-label={label} className="flex items-center gap-3 py-2">
      <span aria-hidden className="h-px flex-1 bg-line" />
      <span aria-hidden className="text-xs font-semibold text-fg-muted">
        {label}
      </span>
      <span aria-hidden className="h-px flex-1 bg-line" />
    </div>
  );
}

function UnreadDivider() {
  const t = useT(timelineMessages);
  return (
    <div
      role="separator"
      aria-label={t('newMessagesDivider')}
      className="flex items-center gap-3 py-1"
    >
      <span aria-hidden className="h-px flex-1 bg-danger" />
      <span aria-hidden className="text-xs font-semibold text-danger-fg">
        {t('newMessagesDivider')}
      </span>
      <span aria-hidden className="h-px flex-1 bg-danger" />
    </div>
  );
}
