import type { ChatClient, MessageView, StoredCallCard, StoredMessage } from '@yanki/core';
import { AlertCircle, Check, Clock, Phone } from 'lucide-react';
import { createContext, memo, Suspense, use, useEffect, useId, useState } from 'react';
import type { FocusEvent, ReactNode } from 'react';
import type { ListItemProps } from '../../ui/index.ts';
import { announce, Avatar, Button, cx, useFormatters, useT } from '../../ui/index.ts';
import { NamePlaceholder, useChatClient, useDirectoryUser, useUserName } from '../../data/index.ts';
import type { FailureNote as FailureNoteData, TimelineEntry } from '../../data/index.ts';
import { PartBoundary } from '../../shell/PartBoundary.tsx';
import { Attachments } from '../../files/box.tsx';
import { textMessages } from '../../text/messages.ts';
import { CALL_KIND, callLine } from '../../text/callLine.ts';
import { Body } from './Body.tsx';
import type { RowActionHandlers } from './MessageActions.tsx';
import { keptEdit, showAbove } from './kept.tsx';
import { timelineMessages } from './messages.ts';
import { dayOf, isKnownKind, rowFacts } from './rows.ts';
import { deleteDialogPart, editorPlacePart, failureNotePart, messageActionsPart } from './parts.ts';
import { MessageSlotsContext } from './slots.ts';
import { useDayStart } from '../../platform/day.ts';

/**
 * A message's actions and its delete dialog load when a row is first hovered or focused, or on
 * idle once the conversation is open (out of the first load; a row at rest carries neither); a
 * refused change's note when a row first has one (`parts.ts`). Each sits in a boundary of its own:
 * a part that cannot be loaded leaves a note in its place and the rest of the row as it is.
 */
const MessageActions = messageActionsPart.Component;
const DeleteDialog = deleteDialogPart.Component;
const FailureNote = failureNotePart.Component;
const EditorPlace = editorPlacePart.Component;
/** The place of the action area's note: the same box the actions draw. */
const ACTION_NOTE =
  'w-max max-w-80 rounded-md border border-line bg-raised px-2 py-1 shadow-popover';

/**
 * The keyboard movement of the timeline (the kit's `useListNavigation`), handed to the rows. Its
 * value changes only when the active row moves, so a new message re-renders no other row.
 */
export const RowNavigation = createContext<{
  readonly getItemProps: (index: number) => ListItemProps;
  readonly activeIndex: number;
} | null>(null);

/**
 * A row's list props with the tab stop of the active row as this render knows it: the latest
 * navigation is read through a ref that is set after the rows render, so a row made active in the
 * same render (a jump's target, P20 (gb)) would otherwise keep the old tab stop.
 */
export function atIndex(props: ListItemProps, index: number, activeIndex: number): ListItemProps {
  if (index === activeIndex) return { ...props, tabIndex: 0, 'data-active': '' };
  const { 'data-active': _active, ...rest } = props;
  return { ...rest, tabIndex: -1 };
}

export interface MessageRowProps {
  readonly entry: TimelineEntry;
  /** It continues the group of the row above (no avatar, name or header line). */
  readonly continued: boolean;
  /** It starts a new day: a day separator goes above it. */
  readonly newDay: boolean;
  /** Position in the list (the keyboard movement's index). */
  readonly index: number;
  readonly self: string | null;
  /** The first unread message: the "new messages" divider goes above it. */
  readonly firstUnread: boolean;
  /** The target of a jump to a `seq`. */
  readonly highlighted: boolean;
  /** The connection is down (passed only to rows with something queued: a send or a change). */
  readonly offline: boolean;
  /**
   * The effective feature level is at least 3 (read once by the list: a row holds no
   * subscription of its own).
   */
  readonly m3: boolean;
  /** This message's refused edit, delete or reaction (the list reads the conversation's notes). */
  readonly failure: FailureNoteData | undefined;
}

type RowDialog =
  { readonly kind: 'delete'; readonly moderator: boolean } | { readonly kind: 'reactions' };

/**
 * One row of the timeline: optional day separator and unread divider, then the message with its
 * reactions, its thread summary (a root) and, while hovered or focused, its actions. Memoized: an
 * entry keeps its object while its message is unchanged (the data layer's contract) and the row
 * gets its grouping as two flags, so a change of one message (a new reaction, an edit) renders
 * that row only, not its neighbours.
 */
export const MessageRow = memo(function MessageRow({
  entry,
  continued,
  newDay,
  index,
  self,
  firstUnread,
  highlighted,
  offline,
  m3,
  failure,
}: MessageRowProps) {
  const t = useT(timelineMessages);
  const words = useT(textMessages);
  const format = useFormatters();
  const navigation = use(RowNavigation);
  const labelId = useId();
  const bodyId = useId();
  const row = rowFacts(entry, self);
  const name = useUserName(row.senderId === '' ? undefined : row.senderId);
  // The sender's name not answered yet: drawn as a placeholder (the row's label says it loads).
  const namePending =
    useDirectoryUser(row.senderId === '' ? undefined : row.senderId) === undefined;
  const itemProps = navigation?.getItemProps(index);
  const stored = entry.kind === 'message' ? entry : undefined;
  // A call card (M5) shows when the call started in the time's place (the card is written when
  // it ends); its row is named by the card's sentence, then by whom and when, like any row.
  const card = stored === undefined ? undefined : callCardOf(stored.message, stored.view);
  const at = card !== undefined && card.startedAt > 0 ? card.startedAt : row.at;
  // The row sits under the day its card was written: a call that began the day before says so.
  const time = at <= 0 ? '' : dayOf(at) === dayOf(row.at) ? format.time(at) : format.dateTime(at);
  // The actions mount while the row is hovered or holds the focus (and while one of its menus or
  // dialogs is open): a row at rest carries none of them.
  const [hover, setHover] = useState(false);
  const [focused, setFocused] = useState(false);
  const [pinned, setPinned] = useState(false);
  // An edit in progress outlives the row (`kept.tsx`): a row drawn again takes it up.
  const [editing, setEditing] = useState(() => keptEdit(entry.key) !== undefined);
  const [dialog, setDialog] = useState<RowDialog | null>(null);
  const tabIndex = navigation === null || navigation.activeIndex === index ? 0 : -1;
  const mention =
    stored === undefined || stored.own || self === null ? null : mentions(stored.view, self);
  const hot = hover || focused || pinned || dialog !== null;

  const onFocus = (event: FocusEvent<HTMLElement>): void => {
    itemProps?.onFocus(event);
    setFocused(true);
  };
  const onBlur = (event: FocusEvent<HTMLElement>): void => {
    if (!(event.relatedTarget instanceof Node && event.currentTarget.contains(event.relatedTarget)))
      setFocused(false);
  };
  const handlers: RowActionHandlers = {
    onEdit: () => {
      setEditing(true);
    },
    onDelete: (moderator) => {
      setDialog({ kind: 'delete', moderator });
    },
    onShowReactions: () => {
      setDialog({ kind: 'reactions' });
    },
    onOpenChange: setPinned,
  };

  return (
    <div
      // Padding, never margin, at the row's edges: the list measures the row's box, and a margin
      // would collapse out of it (Spike C §6).
      className={cx('px-4 pb-0.5', continued ? '' : 'pt-2')}
      data-row={entry.key}
      {...(row.seq === undefined ? {} : { 'data-seq': row.seq.toString() })}
    >
      {newDay ? <DaySeparator at={row.at} /> : null}
      {firstUnread ? <UnreadDivider /> : null}
      <article
        {...itemProps}
        onFocus={onFocus}
        onBlur={onBlur}
        onPointerEnter={() => {
          setHover(true);
        }}
        // A pointer that moves over the row shows its actions even when its entering was never
        // told. When the element under a resting pointer goes (the mention picker's option),
        // Chromium (Edge, Chrome) tells the row drawn there `pointerover` from a container it
        // never said the pointer left; React takes such a move as already handled and sends no
        // enter, and a move inside the row is no entry of its own: the actions stayed hidden
        // until the pointer left the row (docs/m3-pilot.md §5, #14).
        onPointerMove={() => {
          if (!hover) setHover(true);
        }}
        onPointerLeave={() => {
          setHover(false);
        }}
        aria-labelledby={labelId}
        // A card's sentence is already the row's name: not read a second time as its description.
        {...(card === undefined ? { 'aria-describedby': bodyId } : {})}
        // A feed of unknown size (P20 (gj)): the list is virtual, the conversation's length unknown.
        aria-setsize={-1}
        // The jump's target is marked for everyone (P20 (gb)): `aria-current`, a word in the label,
        // and a frame around the row besides the tint (not by colour alone).
        {...(highlighted ? { 'aria-current': 'true' as const } : {})}
        className={cx(
          'group relative flex gap-3 rounded-md border-s-2 px-2 py-0.5 outline-none focus-inset focus-visible:outline-solid hover:bg-hover',
          mention === null ? 'border-transparent' : 'border-accent',
          highlighted ? 'bg-selected ring-2 ring-accent ring-inset' : '',
        )}
      >
        <span id={labelId} className="sr-only">
          {card === undefined ? null : `${callLine(words, format.locale, card.facts, true)}, `}
          {t('messageFrom', { name, time })}
          {mention === null ? '' : `, ${t(mention === 'you' ? 'mentionsYou' : 'mentionsEveryone')}`}
          {highlighted ? `, ${t('jumpTarget')}` : ''}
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
              {at > 0 ? (
                <time
                  dateTime={new Date(at).toISOString()}
                  title={format.dateTime(at)}
                  className="text-xs text-fg-muted"
                >
                  {time}
                </time>
              ) : null}
            </div>
          )}
          {stored === undefined ? (
            <div id={bodyId}>
              <PendingContent entry={entry} offline={offline} />
            </div>
          ) : (
            <StoredContent
              rowKey={entry.key}
              bodyId={bodyId}
              view={stored.view}
              message={stored.message}
              own={stored.own}
              offline={offline}
              m3={m3}
              failure={failure}
              tabIndex={tabIndex}
              editing={editing}
              onEditDone={() => {
                setEditing(false);
              }}
            />
          )}
        </div>
        {/* The row's action area: shown while the row is hovered or focused. */}
        <div data-row-actions className="absolute end-2 top-0.5">
          {hot && stored !== undefined && !editing ? (
            <PartBoundary className={ACTION_NOTE}>
              <Suspense fallback={null}>
                <MessageActions
                  conversationId={stored.message.conversationId}
                  view={stored.view}
                  message={stored.message}
                  own={stored.own}
                  tabIndex={tabIndex}
                  handlers={handlers}
                />
              </Suspense>
            </PartBoundary>
          ) : null}
        </div>
      </article>
      {stored === undefined ? null : (
        <RowDialogs
          dialog={dialog}
          view={stored.view}
          message={stored.message}
          onClose={() => {
            setDialog(null);
          }}
        />
      )}
    </div>
  );
});

/**
 * Whom the message mentions, read from the list the body is shown with: the user by name first
 * (also when everyone is mentioned too, as the Activity kind is), else everyone, else nobody.
 */
function mentions(view: MessageView, self: string): 'you' | 'everyone' | null {
  const list = view.displayMentions;
  if (list === undefined) return null;
  if (list.userIds.includes(self)) return 'you';
  return list.everyone ? 'everyone' : null;
}

function StoredContent({
  rowKey,
  bodyId,
  view,
  message,
  own,
  offline,
  m3,
  failure,
  tabIndex,
  editing,
  onEditDone,
}: {
  rowKey: string;
  bodyId: string;
  view: MessageView;
  message: StoredMessage;
  own: boolean;
  offline: boolean;
  m3: boolean;
  failure: FailureNoteData | undefined;
  tabIndex: number;
  editing: boolean;
  onEditDone: () => void;
}) {
  const t = useT(timelineMessages);
  const slots = use(MessageSlotsContext);
  const conversationId = message.conversationId;
  // The view: an own edit or delete still in the queue shows at once (the pending layer).
  const deleting = view.pending.includes('delete');
  const deleted = message.deletedAt !== undefined || deleting;
  const known = isKnownKind(message.kind);
  const { CallBack, Reactions, ThreadSummary, openThread } = slots;
  const thread = view.thread;
  // A file message's caption may be empty: then only its files are drawn.
  const body =
    view.displayBody === '' && view.attachments !== undefined ? null : (
      <Body body={view.displayBody} mentions={view.displayMentions} />
    );
  // Drawn also under a deleted message: removed while it was being edited, what was typed stays
  // to be copied until the person cancels or saves. A save ends the edit too, though the server can
  // only refuse it: the editor (the composer's) does not look at the message's state.
  const shown = deleted ? null : body;
  const editor = editing ? (
    <PartBoundary className="mt-1" keep={shown}>
      <Suspense fallback={shown}>
        <EditorPlace id={rowKey} view={view} body={shown} onDone={onEditDone} />
      </Suspense>
    </PartBoundary>
  ) : null;
  return (
    <>
      <div id={bodyId}>
        {deleted ? (
          <>
            <p className="text-sm text-fg-muted italic">
              {t(message.deletedByModerator === true ? 'deletedByModerator' : 'deleted')}
            </p>
            {/* A delete still in the queue says that it waits, as an edit does (P20 (gm)). */}
            {deleting && message.deletedAt === undefined ? (
              <p className="flex items-center gap-1 text-xs text-fg-muted">
                <Clock aria-hidden className="size-(--yk-size-icon-sm)" />
                {t(offline ? 'deletingOffline' : 'deleting')}
              </p>
            ) : null}
            {editor}
          </>
        ) : message.kind === CALL_KIND ? (
          <CallCardLine card={message.call}>
            {CallBack !== undefined && callBackable(message.call) ? (
              <CallBack conversationId={conversationId} tabIndex={tabIndex} />
            ) : null}
          </CallCardLine>
        ) : !known ? (
          <p className="text-sm text-fg-muted italic">{t('unsupportedKind')}</p>
        ) : (
          <>
            {editor ?? body}
            {view.attachments === undefined ? null : (
              <Attachments
                conversationId={conversationId}
                attachments={view.attachments}
                tabIndex={tabIndex}
                seq={message.seq}
                show={showAbove}
              />
            )}
            {editing ? null : <Status view={view} message={message} own={own} offline={offline} />}
          </>
        )}
      </div>
      {!deleted && Reactions !== undefined && view.displayReactions.length > 0 ? (
        <Reactions
          conversationId={conversationId}
          view={view}
          tabIndex={tabIndex}
          enabled={m3}
          offline={offline}
        />
      ) : null}
      {message.parentId === undefined &&
      thread !== undefined &&
      thread.replyCount > 0 &&
      ThreadSummary !== undefined &&
      openThread !== undefined ? (
        <ThreadSummary
          conversationId={conversationId}
          view={view}
          tabIndex={tabIndex}
          onOpen={() => {
            openThread(message.id);
          }}
        />
      ) : null}
      {failure === undefined ? null : (
        <PartBoundary className="mt-1">
          <Suspense fallback={null}>
            <FailureNote note={failure} tabIndex={tabIndex} />
          </Suspense>
        </PartBoundary>
      )}
    </>
  );
}

/** A call card's facts in a row: none for another kind, or once the card is deleted. */
function callCardOf(
  message: StoredMessage,
  view: MessageView,
): { readonly facts: StoredCallCard | undefined; readonly startedAt: number } | undefined {
  if (message.kind !== CALL_KIND) return undefined;
  if (message.deletedAt !== undefined || view.pending.includes('delete')) return undefined;
  return { facts: message.call, startedAt: message.call?.startedAt ?? 0 };
}

/**
 * A card this build reads of a call that rang (`text/callLine.ts`' numbers: a direct or group
 * call, a known outcome), not a meeting's: "call back" may be offered on it.
 */
function callBackable(card: StoredCallCard | undefined): boolean {
  return (
    card !== undefined && card.kind > 0 && card.kind < 3 && card.outcome > 0 && card.outcome < 6
  );
}

/**
 * A call card (M5): one quiet line with an icon, not a message body. The eye reads the short form
 * ("Call, 12 min"); a screen reader hears the sentence with its units spelled out once, as the
 * row's name, so the line itself is hidden from it. One icon for every card (the words say how it ended; each further
 * icon costs the first load about 0.15 kB). `data-call-card` holds the call's id (empty for a card
 * this build cannot read): the place a "call back" action attaches to.
 */
function CallCardLine({
  card,
  children,
}: {
  card: StoredCallCard | undefined;
  /** "Call back" (M5), where the calls offer it. */
  children: ReactNode;
}) {
  const words = useT(textMessages);
  const { locale } = useFormatters();
  return (
    <p
      data-call-card={card?.callId ?? ''}
      className="flex items-center gap-1.5 text-sm text-fg-muted"
    >
      <Phone aria-hidden className="size-(--yk-size-icon-sm) shrink-0" />
      <span aria-hidden>{callLine(words, locale, card)}</span>
      {children}
    </p>
  );
}

/** "Edited", an edit on its way, and the sent mark of an own message. */
function Status({
  view,
  message,
  own,
  offline,
}: {
  view: MessageView;
  message: StoredMessage;
  own: boolean;
  offline: boolean;
}) {
  const t = useT(timelineMessages);
  const saving = view.pending.includes('edit');
  const word = saving
    ? t(offline ? 'savingOffline' : 'saving')
    : message.editedAt === undefined
      ? null
      : t('edited');
  if (word === null && !own) return null;
  return (
    <p className="flex items-center gap-1 text-xs text-fg-muted">
      {word === null ? null : (
        // An own message's word is read in the one phrase beside the mark, not here.
        <span className="inline-flex items-center gap-1" {...(own ? { 'aria-hidden': true } : {})}>
          {saving ? <Clock aria-hidden className="size-(--yk-size-icon-sm)" /> : null}
          {word}
        </span>
      )}
      {own ? (
        <span className="inline-flex items-center gap-1">
          <Check aria-hidden className="size-(--yk-size-icon-sm)" />
          {/* One phrase to a screen reader ("edited, Sent": two words apart, P20 (ha) 6, (hc) 3),
              one mark to the eye. */}
          <span className="sr-only">{word === null ? t('sent') : `${word}, ${t('sent')}`}</span>
        </span>
      ) : null}
    </p>
  );
}

function RowDialogs({
  dialog,
  view,
  message,
  onClose,
}: {
  dialog: RowDialog | null;
  view: MessageView;
  message: StoredMessage;
  onClose: () => void;
}) {
  const { ReactionDetail } = use(MessageSlotsContext);
  // A dialog stays mounted once opened, so closing it returns the focus where it came from.
  const [used, setUsed] = useState<{ readonly delete: boolean; readonly reactions: boolean }>({
    delete: false,
    reactions: false,
  });
  if (dialog !== null && !used[dialog.kind]) setUsed({ ...used, [dialog.kind]: true });
  const onOpenChange = (open: boolean): void => {
    if (!open) onClose();
  };
  // A row whose dialogs were never opened carries no boundary (the timeline is a hot path).
  if (!used.delete && !used.reactions) return null;
  return (
    // A dialog whose code cannot be loaded closes (the note stands under the message): a retry
    // then only loads the code, and the dialog opens at the next ask, never by itself.
    <PartBoundary className="mt-1 px-2" onFailed={onClose}>
      <Suspense fallback={null}>
        {used.delete ? (
          <DeleteDialog
            open={dialog?.kind === 'delete'}
            moderator={dialog?.kind === 'delete' && dialog.moderator}
            message={message}
            onOpenChange={onOpenChange}
          />
        ) : null}
        {ReactionDetail === undefined || !used.reactions ? null : (
          <ReactionDetail
            conversationId={message.conversationId}
            view={view}
            open={dialog?.kind === 'reactions'}
            onOpenChange={onOpenChange}
          />
        )}
      </Suspense>
    </PartBoundary>
  );
}

function PendingContent({ entry, offline }: { entry: TimelineEntry; offline: boolean }) {
  if (entry.kind !== 'pending') return null;
  const { entry: send } = entry;
  return (
    <>
      <div className="text-fg-muted">
        {send.body === '' && send.attachments !== undefined ? null : (
          <Body body={send.body} mentions={send.mentions} />
        )}
      </div>
      {send.attachments === undefined ? null : (
        <Attachments
          conversationId={send.conversationId}
          attachments={send.attachments}
          tabIndex={-1}
          pending
        />
      )}
      {send.state === 'failed' ? (
        <FailedSend clientMsgId={send.clientMsgId} error={send.error} />
      ) : (
        <QueuedSend
          conversationId={send.conversationId}
          clientMsgId={send.clientMsgId}
          offline={offline}
        />
      )}
    </>
  );
}

/**
 * A send on its way. While the connection is down it waits, and the user may give it up (P20 (gy)
 * 3): the client's ordinary delete by its `clientMsgId` ("İşlem kuyruğu (T14)" rule 3). A send
 * whose frame never left is removed and never sent (the row goes); one whose frame may have left
 * gets a delete queued behind it, and the row says so until the message arrives deleted. A queued
 * send is not edited.
 *
 * Which of the two happened is read from the client after the delete, not from the row's props:
 * the frame may leave between the draw and the click (a reconnect's `Welcome`). The given-up state
 * is read from the operation queue too (a queued delete on this send), so a row drawn again (the
 * list scrolled, the conversation switched, a reload) still says it.
 */
function QueuedSend({
  conversationId,
  clientMsgId,
  offline,
}: {
  conversationId: string;
  clientMsgId: string;
  offline: boolean;
}) {
  const t = useT(timelineMessages);
  const client = useChatClient();
  const [givenUp, setGivenUp] = useState(false);
  useEffect(() => {
    let live = true;
    deleteQueued(client, conversationId, clientMsgId).then(
      (queued) => {
        if (live && queued) setGivenUp(true);
      },
      () => undefined,
    );
    return () => {
      live = false;
    };
  }, [client, conversationId, clientMsgId]);
  if (givenUp)
    return (
      <p className="flex items-center gap-1 text-xs text-fg-muted">
        <Clock aria-hidden className="size-(--yk-size-icon-sm)" />
        {t(offline ? 'deletingOffline' : 'deleting')}
      </p>
    );
  return (
    <div className="flex flex-wrap items-center gap-2 text-xs text-fg-muted">
      <span className="inline-flex items-center gap-1">
        <Clock aria-hidden className="size-(--yk-size-icon-sm)" />
        {t(offline ? 'pendingOffline' : 'pending')}
      </span>
      {offline ? (
        <Button
          size="sm"
          variant="ghost"
          onClick={() => {
            setGivenUp(true);
            client.deleteMessage(conversationId, { clientMsgId }).then(
              () => {
                // Gone: removed before it left, nothing will be sent. Still there (or unknown):
                // the frame had left and a delete waits behind it.
                client.messageView(conversationId, { clientMsgId }).then(
                  (view) => {
                    announce(t(view === undefined ? 'giveUpDone' : 'deletingOffline'));
                  },
                  () => {
                    announce(t('deletingOffline'));
                  },
                );
              },
              () => {
                setGivenUp(false);
                announce(t('giveUpFailed'), 'assertive');
              },
            );
          }}
        >
          {t('giveUp')}
        </Button>
      ) : null}
    </div>
  );
}

/** A delete of the send `clientMsgId` waits in the operation queue (the user gave it up). */
async function deleteQueued(
  client: ChatClient,
  conversationId: string,
  clientMsgId: string,
): Promise<boolean> {
  const view = await client.messageView(conversationId, { clientMsgId });
  return view?.pending.includes('delete') === true;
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

function DaySeparator({ at }: { at: number }) {
  const t = useT(timelineMessages);
  const format = useFormatters();
  // A subscription to the local day (platform/day.ts, the list's midnight timer), not a read of the
  // clock in render: the React Compiler keeps such a read's first answer for the separator's life,
  // and a conversation left open overnight showed yesterday's messages under "today" beside the
  // new day's own "today" (m5-web-test-compiler).
  const today = useDayStart();
  const day = dayOf(at);
  const label =
    day === dayOf(today)
      ? t('today')
      : day === dayOf(today - 1)
        ? t('yesterday')
        : format.date(at, 'full');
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
