import { ArrowDown } from 'lucide-react';
import { forwardRef, memo, useEffect, useMemo, useRef, useState } from 'react';
import type { KeyboardEvent, Ref } from 'react';
import { Virtuoso } from 'react-virtuoso';
import type { ListProps as VirtuosoListProps, VirtuosoHandle } from 'react-virtuoso';
import {
  useConnectionState,
  useConversationFocus,
  useDirectoryCache,
  usePageReadable,
  useSelfId,
  useTimeline,
} from '../../data/index.ts';
import type { Timeline, TimelineEntry } from '../../data/index.ts';
import type { ListProps } from '../../ui/index.ts';
import { announce, Banner, Button, Spinner, useListNavigation, useT } from '../../ui/index.ts';
import { MessageRow, RowNavigation } from './MessageRow.tsx';
import { timelineMessages } from './messages.ts';
import { useConversationStatus } from './status.ts';

/**
 * The virtual list's settings. Spike C's (docs/spike-c-message-list.md §6): measured rows, a
 * prepend that lowers `firstItemIndex`, resize corrections applied in the same frame
 * (`skipAnimationFrameInResizeObserver`). Added by this package after measuring the jump while
 * scrolling up through history (`clients/tools/web-perf`, its README has the numbers): older pages
 * are asked for while the reader is still `prefetchRows` rows below the window's top, so a page is
 * prepended above the rendered rows instead of at the screen's edge, and rows not measured yet are
 * estimated at one line. With both the jump is gone at native speed (0 px, against 238 px with
 * Spike C's settings alone); `increaseViewportBy` did not help and is not used. Under 4x CPU
 * throttling it is not gone (the README's open points): fewer frames jump, the largest is larger.
 *
 * `VITE_YANKI_TIMELINE_VARIANT=spike-c` exists for that tool only, which builds the app once more
 * to measure the jump before the change; a product build never sets it.
 */
const LIST_SETTINGS =
  (import.meta.env.VITE_YANKI_TIMELINE_VARIANT as string | undefined) === 'spike-c'
    ? { list: { skipAnimationFrameInResizeObserver: true }, prefetchRows: 0 }
    : {
        list: { skipAnimationFrameInResizeObserver: true, defaultItemHeight: 28 },
        prefetchRows: 25,
      };

/**
 * How far a jump or the first unread message may reach into history by loading pages (the plan
 * keeps a timeline window to about 2k messages, §6). A target further back waits for the
 * engine's detached ranges (`loadAround`, P19 f). Open point for the lead: reaching a first unread
 * message far back loads up to 40 pages one after another behind a spinner, and the window then
 * keeps every row it loaded (each store change re-reads it); capping the unread reach is a
 * decision about where a busy conversation opens.
 */
const REACH_LIMIT = 2_000;

/** What is on screen is read this long after the list last moved. */
const SEEN_DELAY_MS = 150;

/** New messages arriving within this window are announced together. */
const ANNOUNCE_DELAY_MS = 1_500;

export interface ConversationTimelineProps {
  readonly conversationId: string;
  /**
   * Show the message with this `seq` in its surroundings (P19 (f): a search result, an Activity
   * item). The conversation route's `seq` search parameter passes it (see `index.ts`); a new value
   * jumps again.
   */
  readonly targetSeq?: bigint | undefined;
  /** The user went back to the newest messages: the caller drops the target (the URL's `seq`). */
  readonly onLeaveTarget?: (() => void) | undefined;
}

/**
 * The timeline of one conversation: opens at the newest message, at the first unread one or at a
 * target `seq`; loads history on the way up without moving what is on screen; follows new
 * messages only while the reader is at the bottom; reports what was seen. A conversation the user
 * does not know or no longer belongs to says so instead.
 */
export function ConversationTimeline({
  conversationId,
  targetSeq,
  onLeaveTarget,
}: ConversationTimelineProps) {
  // Typing indicators and the server's focus rules need the open conversation in the focus set.
  useConversationFocus(conversationId);
  const t = useT(timelineMessages);
  const status = useConversationStatus(conversationId);
  // The read cursor when the conversation opened, taken from its first known view: the unread
  // divider stays where it was while the reader moves the cursor.
  const [opened, setOpened] = useState<{ readonly id: string; readonly unreadAfter?: bigint }>();
  if (status.kind === 'known' && opened?.id !== conversationId) {
    const { view } = status;
    setOpened(
      view.unread > 0n
        ? { id: conversationId, unreadAfter: view.lastReadSeq }
        : { id: conversationId },
    );
  }
  if (status.kind === 'unknown')
    return (
      <div className="flex h-full items-center justify-center p-6 text-fg-muted">
        <p>{t('conversationUnknown')}</p>
      </div>
    );
  if (opened?.id !== conversationId)
    return (
      <div className="flex h-full items-center justify-center" aria-busy>
        <Spinner label={t('conversationLoading')} />
      </div>
    );
  // Keyed: everything held for one conversation (the window, the placement, what was announced)
  // starts again for another; the route reuses this component when only its parameter changes.
  return (
    <OpenTimeline
      key={conversationId}
      conversationId={conversationId}
      unreadAfter={opened.unreadAfter}
      targetSeq={targetSeq}
      onLeaveTarget={onLeaveTarget}
    />
  );
}

/**
 * The timeline once the conversation is known. Its props are plain values, so a change of the
 * conversation's view (its read cursor after a seen report, its unread count) does not render it.
 */
const OpenTimeline = memo(function OpenTimeline({
  conversationId,
  unreadAfter,
  targetSeq,
  onLeaveTarget,
}: {
  conversationId: string;
  unreadAfter: bigint | undefined;
  targetSeq: bigint | undefined;
  onLeaveTarget: (() => void) | undefined;
}) {
  const readable = usePageReadable();
  const timeline = useTimeline(conversationId, { readable });
  const t = useT(timelineMessages);
  useAnnouncements(timeline.entries, timeline.loaded, readable);
  if (!timeline.loaded)
    return (
      <div className="flex h-full items-center justify-center" aria-busy>
        <Spinner label={t('conversationLoading')} />
      </div>
    );
  return (
    <TimelineList
      timeline={timeline}
      unreadAfter={unreadAfter}
      targetSeq={targetSeq}
      onLeaveTarget={onLeaveTarget}
    />
  );
});

type Placement =
  | {
      readonly kind: 'latest';
      readonly notice?: 'jumpUnavailable' | 'jumpNotFound' | 'jumpOffline';
    }
  | {
      readonly kind: 'index';
      readonly index: number;
      readonly key: string;
      readonly jump: boolean;
    };

interface ListContext {
  readonly timeline: Timeline;
  readonly listProps: ListProps;
  readonly onKeyDown: (event: KeyboardEvent<HTMLElement>) => void;
  readonly label: string;
}

function TimelineList({
  timeline,
  unreadAfter,
  targetSeq,
  onLeaveTarget,
}: {
  timeline: Timeline;
  unreadAfter: bigint | undefined;
  targetSeq: bigint | undefined;
  onLeaveTarget: (() => void) | undefined;
}) {
  const t = useT(timelineMessages);
  const self = useSelfId();
  const offline = useConnectionState() !== 'online';
  const virtuoso = useRef<VirtuosoHandle>(null);
  const scroller = useRef<HTMLElement | null>(null);
  const { entries, firstItemIndex } = timeline;

  // ---- Where the list opens and where a jump goes.
  const firstUnreadKey = useMemo(() => {
    if (unreadAfter === undefined) return undefined;
    return entries.find(
      (entry) => entry.kind === 'message' && !entry.own && entry.message.seq > unreadAfter,
    )?.key;
  }, [entries, unreadAfter]);
  const [request, setRequest] = useState<{ readonly seq: bigint | undefined; readonly id: number }>(
    () => ({ seq: targetSeq, id: 0 }),
  );
  if (targetSeq !== request.seq) setRequest({ seq: targetSeq, id: request.id + 1 });
  const outcome = locate(timeline, request.seq, unreadAfter, self);
  const resolved = outcome === 'load' ? undefined : outcome;
  // An older page first: the window loads it, the next render locates again.
  const needsOlder = outcome === 'load' && !timeline.loadingOlder;
  useEffect(() => {
    if (needsOlder) timeline.loadOlder();
  }, [needsOlder, timeline]);
  // The list mounts once, at the first placement; later requests move it in place.
  const [initial, setInitial] = useState<Placement>();
  if (initial === undefined && resolved !== undefined) setInitial(resolved);
  const resolvedIndex = resolved?.kind === 'index' ? resolved.index : -1;
  const scrolled = useRef(0);
  useEffect(() => {
    if (resolved === undefined || request.id === 0 || scrolled.current === request.id) return;
    scrolled.current = request.id;
    virtuoso.current?.scrollToIndex(
      resolvedIndex >= 0
        ? { index: resolvedIndex, align: 'center' }
        : { index: 'LAST', align: 'end' },
    );
  }, [resolved, resolvedIndex, request.id]);
  // The jump's target stays marked until the user goes back to the newest messages.
  const [dismissed, setDismissed] = useState(-1);
  const highlight =
    resolved?.kind === 'index' && resolved.jump && dismissed !== request.id
      ? resolved.key
      : undefined;
  const notice =
    resolved?.kind === 'latest' && dismissed !== request.id ? resolved.notice : undefined;

  // ---- Following new messages, the "new messages" button.
  const [atBottom, setAtBottom] = useState(true);
  const [bottomSeq, setBottomSeq] = useState<bigint>(() => newestSeq(entries));
  const unseen = useMemo(() => {
    if (atBottom) return 0;
    let count = 0;
    for (const entry of entries)
      if (entry.kind === 'message' && !entry.own && entry.message.seq > bottomSeq) count += 1;
    return count;
  }, [atBottom, entries, bottomSeq]);
  // An own send just appended: follow it even when scrolled up (the user wrote it).
  const tail = entries.at(-1);
  const tailSend = tail?.kind === 'pending' ? tail.key : undefined;
  const followedSend = useRef(tailSend);
  const followOutput = (bottom: boolean): 'auto' | false => {
    if (tailSend !== undefined && tailSend !== followedSend.current) {
      followedSend.current = tailSend;
      return 'auto';
    }
    return bottom ? 'auto' : false;
  };

  const goToLatest = (): void => {
    setDismissed(request.id);
    virtuoso.current?.scrollToIndex({ index: 'LAST', align: 'end', behavior: 'auto' });
    onLeaveTarget?.();
  };
  // The target's page could not be fetched: ask again, and move to the target once it is there.
  const retryTarget = (): void => {
    setRequest({ seq: request.seq, id: request.id + 1 });
    timeline.loadOlder();
  };

  // ---- What was seen: the lowest fully visible row's `seq`, while the page is readable.
  // Read once the list is still: reading row boxes while it scrolls would force a layout in every
  // frame (measured: the largest script cost of a fast scroll under 4x throttling).
  const seenTimer = useRef(0);
  const reportSeen = (): void => {
    window.clearTimeout(seenTimer.current);
    seenTimer.current = window.setTimeout(() => {
      const element = scroller.current;
      if (element === null) return;
      const seq = lowestVisibleSeq(element);
      if (seq !== undefined) timeline.markSeen(seq);
    }, SEEN_DELAY_MS);
  };
  useEffect(() => {
    reportSeen();
  });
  useEffect(
    () => () => {
      window.clearTimeout(seenTimer.current);
    },
    [],
  );

  // ---- Keyboard: one tab stop, arrows move between messages (the kit's list movement).
  // No row is active until the list gets the focus (the newest one then): before that the list
  // itself is the tab stop, and a new message changes nothing the rows read.
  const [activeKey, setActiveKey] = useState<string>();
  const activeIndex =
    activeKey === undefined ? -1 : entries.findIndex((entry) => entry.key === activeKey);
  const navigation = useListNavigation({
    count: entries.length,
    activeIndex,
    onActiveIndexChange: (index) => {
      setActiveKey(entries.at(index)?.key);
    },
    ensureVisible: (index) => {
      if (index >= 0) virtuoso.current?.scrollIntoView({ index, behavior: 'auto' });
    },
  });
  const latestNavigation = useRef(navigation);
  useEffect(() => {
    latestNavigation.current = navigation;
  });
  const rowNavigation = useMemo(
    () => ({
      getItemProps: (index: number) => latestNavigation.current.getItemProps(index),
      activeIndex,
    }),
    // Rows re-render when the active row moves or the window grows at the top (their index).
    // eslint-disable-next-line react-hooks/exhaustive-deps -- the latest navigation is read through the ref
    [activeIndex, firstItemIndex],
  );

  const listProps = navigation.getListProps();
  const context: ListContext = {
    timeline,
    listProps: {
      ...listProps,
      onFocus: (event) => {
        if (activeIndex < 0 && event.target === event.currentTarget) {
          const newest = entries.at(-1)?.key;
          if (newest !== undefined) setActiveKey(newest);
        }
        listProps.onFocus(event);
      },
    },
    onKeyDown: navigation.onKeyDown,
    label: t('timelineLabel'),
  };

  if (initial === undefined)
    return (
      <div className="flex h-full items-center justify-center" aria-busy>
        <Spinner label={t('conversationLoading')} />
      </div>
    );
  if (entries.length === 0)
    return (
      <div className="flex h-full items-center justify-center p-6 text-fg-muted">
        <p>{t('emptyConversation')}</p>
      </div>
    );

  return (
    <div className="relative flex h-full min-h-0 flex-col">
      {notice === undefined && highlight === undefined ? null : (
        <div className="border-b border-line p-2">
          <Banner
            tone={notice === undefined ? 'info' : 'warning'}
            action={
              <div className="flex flex-wrap gap-2">
                {notice === 'jumpOffline' ? (
                  <Button size="sm" variant="secondary" onClick={retryTarget}>
                    {t('historyRetry')}
                  </Button>
                ) : null}
                <Button size="sm" variant="secondary" onClick={goToLatest}>
                  {t('jumpToLatest')}
                </Button>
              </div>
            }
          >
            {notice === undefined ? t('jumpShown') : t(notice)}
          </Banner>
        </div>
      )}
      <RowNavigation value={rowNavigation}>
        <Virtuoso<TimelineEntry, ListContext>
          ref={virtuoso}
          scrollerRef={(element) => {
            scroller.current = element instanceof HTMLElement ? element : null;
          }}
          className="min-h-0 flex-1"
          // One tab stop: the feed inside (its arrow, Page and Home/End keys move between messages).
          tabIndex={-1}
          data={entries}
          context={context}
          firstItemIndex={firstItemIndex}
          initialTopMostItemIndex={
            initial.kind === 'index'
              ? { index: initial.index, align: initial.jump ? 'center' : 'start' }
              : { index: 'LAST', align: 'end' }
          }
          computeItemKey={(_index, entry) => entry.key}
          followOutput={followOutput}
          atBottomStateChange={(bottom) => {
            setAtBottom(bottom);
            if (!bottom) setBottomSeq(newestSeq(entries));
            reportSeen();
          }}
          atBottomThreshold={48}
          rangeChanged={(range) => {
            reportSeen();
            // Older pages come while the reader is still some rows below the window's top: the
            // rows they add are above the rendered range, so the list keeps the reader's place
            // without a correction on screen.
            if (
              range.startIndex - firstItemIndex < LIST_SETTINGS.prefetchRows &&
              timeline.hasOlder &&
              !timeline.olderFailed
            )
              timeline.loadOlder();
          }}
          startReached={() => {
            if (timeline.hasOlder && !timeline.olderFailed) timeline.loadOlder();
          }}
          components={COMPONENTS}
          itemContent={(index, entry) => {
            const position = index - firstItemIndex;
            return (
              <MessageRow
                entry={entry}
                previous={position > 0 ? entries.at(position - 1) : undefined}
                index={position}
                self={self}
                firstUnread={entry.key === firstUnreadKey}
                highlighted={entry.key === highlight}
                offline={offline && entry.kind === 'pending'}
              />
            );
          }}
          {...LIST_SETTINGS.list}
        />
      </RowNavigation>
      {atBottom ? null : (
        <div className="pointer-events-none absolute inset-x-0 bottom-3 flex justify-center">
          <Button
            size="sm"
            variant={unseen > 0 ? 'primary' : 'secondary'}
            className="pointer-events-auto shadow-popover"
            onClick={goToLatest}
          >
            <ArrowDown aria-hidden className="size-(--yk-size-icon-sm)" />
            {t('newMessagesButton', { count: unseen })}
          </Button>
        </div>
      )}
    </div>
  );
}

/** Where the list opens for a request; `load` when an older page must come first. */
function locate(
  timeline: Timeline,
  targetSeq: bigint | undefined,
  unreadAfter: bigint | undefined,
  self: string | null,
): Placement | 'load' {
  const { entries } = timeline;
  const lowest = lowestSeq(entries);
  const canLoad = timeline.hasOlder && !timeline.olderFailed && entries.length < REACH_LIMIT;
  if (targetSeq !== undefined) {
    const index = entries.findIndex(
      (entry) => entry.kind === 'message' && entry.message.seq === targetSeq,
    );
    const entry = entries.at(index);
    if (index >= 0 && entry !== undefined)
      return { kind: 'index', index, key: entry.key, jump: true };
    if (lowest === undefined || targetSeq < lowest) {
      if (canLoad || timeline.loadingOlder) return 'load';
      // The server could not be reached for the page that holds it (offline, or it refused).
      if (timeline.olderFailed && entries.length < REACH_LIMIT)
        return { kind: 'latest', notice: 'jumpOffline' };
      return { kind: 'latest', notice: 'jumpUnavailable' };
    }
    return { kind: 'latest', notice: 'jumpNotFound' };
  }
  if (unreadAfter !== undefined) {
    const index = entries.findIndex(
      (entry) =>
        entry.kind === 'message' &&
        entry.message.senderId !== self &&
        entry.message.seq > unreadAfter,
    );
    const entry = entries.at(index);
    const reached = lowest !== undefined && lowest <= unreadAfter + 1n;
    if (index >= 0 && entry !== undefined && (reached || !canLoad))
      return { kind: 'index', index, key: entry.key, jump: false };
    if (!reached && (canLoad || timeline.loadingOlder)) return 'load';
  }
  return { kind: 'latest' };
}

function lowestSeq(entries: readonly TimelineEntry[]): bigint | undefined {
  for (const entry of entries) if (entry.kind === 'message') return entry.message.seq;
  return undefined;
}

function newestSeq(entries: readonly TimelineEntry[]): bigint {
  for (let index = entries.length - 1; index >= 0; index -= 1) {
    const entry = entries.at(index);
    if (entry?.kind === 'message') return entry.message.seq;
  }
  return 0n;
}

/** The highest `seq` of a row that is wholly on screen (or fills the screen). */
function lowestVisibleSeq(element: HTMLElement): bigint | undefined {
  const viewport = element.getBoundingClientRect();
  const rows = element.querySelectorAll<HTMLElement>('[data-seq]');
  for (let index = rows.length - 1; index >= 0; index -= 1) {
    const row = rows.item(index);
    const box = row.getBoundingClientRect();
    const whole = box.top >= viewport.top - 1 && box.bottom <= viewport.bottom + 1;
    const filling = box.top <= viewport.top && box.bottom >= viewport.bottom;
    if (whole || filling) return BigInt(row.dataset.seq ?? '0');
  }
  return undefined;
}

/**
 * Screen readers hear new messages of others without a flood: what arrives within a short window
 * is one announcement ("Ali: new message", or "3 new messages"), only while the page is readable.
 */
function useAnnouncements(
  entries: readonly TimelineEntry[],
  loaded: boolean,
  readable: boolean,
): void {
  const t = useT(timelineMessages);
  const directory = useDirectoryCache();
  // Undefined until the first read: what the conversation opens with is not news.
  const announced = useRef<bigint>(undefined);
  const pending = useRef<{ count: number; senderId: string; timer: number } | null>(null);
  useEffect(() => {
    if (!loaded) return;
    const before = announced.current;
    announced.current = newestSeq(entries);
    if (before === undefined) return;
    const fresh: string[] = [];
    for (const entry of entries) {
      if (entry.kind === 'message' && !entry.own && entry.message.seq > before)
        fresh.push(entry.message.senderId);
    }
    const last = fresh.at(-1);
    if (!readable || last === undefined) return;
    const batch = pending.current ?? { count: 0, senderId: last, timer: 0 };
    batch.count += fresh.length;
    batch.senderId = last;
    if (pending.current === null) {
      pending.current = batch;
      batch.timer = window.setTimeout(() => {
        pending.current = null;
        if (batch.count === 1) {
          const user = directory.get(batch.senderId);
          announce(t('announceOne', { name: user?.displayName ?? t('someone') }));
        } else {
          announce(t('announceMany', { count: batch.count }));
        }
      }, ANNOUNCE_DELAY_MS);
    }
  }, [entries, loaded, readable, directory, t]);
  useEffect(
    () => () => {
      if (pending.current !== null) window.clearTimeout(pending.current.timer);
    },
    [],
  );
}

// ---- Virtuoso's parts (module-level: their identity must not change between renders).

const FeedList = forwardRef(function FeedList(
  { context, ...props }: VirtuosoListProps & { context: ListContext },
  ref: Ref<HTMLDivElement>,
) {
  const { listProps, onKeyDown, label, timeline } = context;
  return (
    // The kit's list movement: the feed is the tab stop and takes the arrow keys (P16 (d)).
    // eslint-disable-next-line jsx-a11y/no-noninteractive-element-interactions -- see above
    <div
      {...props}
      role="feed"
      aria-label={label}
      aria-busy={timeline.loadingOlder}
      onKeyDown={onKeyDown}
      onFocus={listProps.onFocus}
      ref={(element) => {
        setRef(ref, element);
        const cleanup = listProps.ref(element);
        return () => {
          cleanup?.();
          setRef(ref, null);
        };
      }}
    />
  );
});

function setRef(ref: Ref<HTMLDivElement>, element: HTMLDivElement | null): void {
  if (typeof ref === 'function') ref(element);
  else if (ref !== null) ref.current = element;
}

function HistoryHeader({ context }: { context: ListContext }) {
  const t = useT(timelineMessages);
  const { timeline } = context;
  // One height in every state: a header that grows or shrinks would move the rows below it.
  return (
    <div className="flex h-(--yk-size-control-lg) items-center justify-center gap-2 px-4 text-xs text-fg-muted">
      {timeline.olderFailed ? (
        <>
          <span>{t('historyFailed')}</span>
          <Button
            size="sm"
            variant="ghost"
            onClick={() => {
              timeline.loadOlder();
            }}
          >
            {t('historyRetry')}
          </Button>
        </>
      ) : timeline.hasOlder ? (
        timeline.loadingOlder ? (
          <Spinner size="sm" label={t('historyLoading')} />
        ) : null
      ) : (
        <span>{t('historyStart')}</span>
      )}
    </div>
  );
}

function Footer() {
  return <div className="h-2" />;
}

const COMPONENTS = {
  List: FeedList,
  Header: HistoryHeader,
  Footer,
} as const;
