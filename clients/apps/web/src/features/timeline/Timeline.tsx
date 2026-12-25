import { FEATURE_LEVEL_M3 } from '@yanki/core';
import { ArrowDown } from 'lucide-react';
import {
  forwardRef,
  memo,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  useSyncExternalStore,
} from 'react';
import type { KeyboardEvent, Ref } from 'react';
import { flushSync } from 'react-dom';
import { Virtuoso } from 'react-virtuoso';
import type { ListProps as VirtuosoListProps, VirtuosoHandle } from 'react-virtuoso';
import {
  useConnectionState,
  useConversation,
  useConversationFocus,
  useConversationStatus,
  useDirectoryCache,
  useDrafts,
  useFeatureLevel,
  useOperationFailures,
  usePageReadable,
  useSelfId,
  useTimeline,
} from '../../data/index.ts';
import type { Timeline, TimelineEntry, TimelineStart } from '../../data/index.ts';
import type { ListProps } from '../../ui/index.ts';
import { announce, Banner, Button, Spinner, useListNavigation, useT } from '../../ui/index.ts';
import { atIndex, MessageRow, RowNavigation } from './MessageRow.tsx';
import { failureOf, groupingOf, queued } from './rows.ts';
import { boxOf, KeptList, keptSize, pageLook, restoredState } from './keptList.ts';
import type { Restore, RowInputs } from './keptList.ts';
import { anchoredTop, firstStretch, rangesOf, stillToMeasure } from './measuredOpen.ts';
import type { Anchor } from './measuredOpen.ts';
import { bringBackEdits, forgetEdits, KeptParts, typedRow } from './kept.tsx';
import { focusRowWhenDrawn, onJumpAgain } from './target.ts';
import { timelineMessages } from './messages.ts';

/** The size the list gives a row it has not measured (see {@link LIST_SETTINGS}). */
const DEFAULT_ROW_HEIGHT = 28;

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
 * to measure the jump before the change; a product build never sets it. That build also leaves
 * out the revisit from kept sizes (`keepSizes`, m3-web-switch3): it has no size for an unmeasured
 * row.
 */
const LIST_SETTINGS =
  (import.meta.env.VITE_YANKI_TIMELINE_VARIANT as string | undefined) === 'spike-c'
    ? { list: { skipAnimationFrameInResizeObserver: true }, prefetchRows: 0, keepSizes: false }
    : {
        list: { skipAnimationFrameInResizeObserver: true, defaultItemHeight: DEFAULT_ROW_HEIGHT },
        prefetchRows: 25,
        keepSizes: true,
      };

/**
 * The rows a placement first draws off screen to measure (m3-web-open): about a screen of short
 * rows; more are drawn, in the same step, when they do not fill the screen.
 */
const MEASURE_ROWS = 24;

/** The scroller's own style in react-virtuoso 4 (the box the rows are measured in copies it). */
const MEASURE_STYLE = {
  height: '100%',
  outline: 'none',
  overflowY: 'auto',
  position: 'relative',
  visibility: 'hidden',
} as const;

/** How far above its end the list still counts as at the bottom (it follows new rows there). */
const AT_BOTTOM_THRESHOLD = 48;

/** What is on screen is read this long after the list last moved. */
const SEEN_DELAY_MS = 150;

/** New messages arriving within this window are announced together. */
const ANNOUNCE_DELAY_MS = 1_500;

export interface ConversationTimelineProps {
  readonly conversationId: string;
  /**
   * Show the message with this `seq` in its surroundings (P19 (f): a search result, an Activity
   * item). The conversation route's `seq` search parameter passes it (see `index.ts`); a new value
   * jumps again, and its removal (Back) returns to the newest messages.
   */
  readonly targetSeq?: bigint | undefined;
  /** The user went back to the newest messages: the caller drops the target (the URL's `seq`). */
  readonly onLeaveTarget?: (() => void) | undefined;
  /**
   * The target takes the focus when shown (P20 (gb); default): `false` while the thread panel
   * shows the target instead (a reply: the panel's row takes it).
   */
  readonly focusTarget?: boolean | undefined;
}

/**
 * The timeline of one conversation: opens at the newest message, at the first unread one or at a
 * target `seq` (in its surroundings, without paging there: the window is the shared hooks'
 * bounded one); loads history on the way up and newer messages on the way down without moving
 * what is on screen; follows new messages only while the reader is at the bottom; reports what
 * was seen. A conversation the user does not know or no longer belongs to says so instead.
 */
export function ConversationTimeline({
  conversationId,
  targetSeq,
  onLeaveTarget,
  focusTarget = true,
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
  const drafts = useDrafts();
  const unknown = status.kind === 'unknown';
  useEffect(() => {
    if (unknown) forgetEdits(conversationId, drafts);
  }, [unknown, conversationId, drafts]);
  if (unknown)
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
    <>
      <OpenTimeline
        key={conversationId}
        conversationId={conversationId}
        unreadAfter={opened.unreadAfter}
        targetSeq={targetSeq}
        onLeaveTarget={onLeaveTarget}
        focusTarget={focusTarget}
      />
      <KeptParts conversationId={conversationId} />
    </>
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
  focusTarget,
}: {
  conversationId: string;
  unreadAfter: bigint | undefined;
  targetSeq: bigint | undefined;
  onLeaveTarget: (() => void) | undefined;
  focusTarget: boolean;
}) {
  const readable = usePageReadable();
  const drafts = useDrafts();
  // Before the rows: each looks once, when it mounts, for an edit of its message.
  useState(() => {
    bringBackEdits(conversationId, drafts);
  });
  // Where the window opens; later targets move it (below).
  const [start] = useState<TimelineStart>(() =>
    targetSeq !== undefined
      ? { at: 'seq', seq: targetSeq }
      : unreadAfter !== undefined
        ? { at: 'unread', after: unreadAfter }
        : { at: 'latest' },
  );
  const timeline = useTimeline(conversationId, { readable, start });
  const { jumpTo, showLatest } = timeline;
  const t = useT(timelineMessages);
  useAnnouncements(timeline.entries, timeline.loaded, readable);

  // A new target jumps; a target that goes away (Back to the address without one) returns to the
  // newest messages. `left` is the target the user left with "back to the newest": its removal
  // from the address is not a second request.
  const target = useRef(targetSeq);
  const left = useRef<bigint>(undefined);
  useEffect(() => {
    const previous = target.current;
    target.current = targetSeq;
    if (targetSeq === previous) return;
    if (targetSeq !== undefined) {
      jumpTo(targetSeq);
    } else if (previous !== left.current) {
      showLatest();
    }
    left.current = undefined;
  }, [targetSeq, jumpTo, showLatest]);
  // A message link to the address already shown jumps again (`requestJumpAgain`); the count
  // lets the list take the same target as a new one (tab stop and focus).
  const [jumpRequest, setJumpRequest] = useState(0);
  useEffect(
    () =>
      onJumpAgain((id, seq) => {
        if (id !== conversationId) return;
        setJumpRequest((count) => count + 1);
        jumpTo(seq);
      }),
    [conversationId, jumpTo],
  );
  // The jump ended in the window (back to the newest, a new own message went there, or the reader
  // reached the newest message): the
  // address drops its `seq`, so a reload does not jump again.
  const jumping = timeline.jump !== undefined;
  const hadJump = useRef(jumping);
  useEffect(() => {
    if (hadJump.current && !jumping && target.current !== undefined) {
      left.current = target.current;
      onLeaveTarget?.();
    }
    hadJump.current = jumping;
  }, [jumping, onLeaveTarget]);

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
      focusTarget={focusTarget}
      jumpRequest={jumpRequest}
    />
  );
});

interface ListContext {
  readonly timeline: Timeline;
  readonly listProps: ListProps;
  readonly onKeyDown: (event: KeyboardEvent<HTMLElement>) => void;
  readonly label: string;
  /** The window's first row is drawn: the start-of-conversation marker may be read (P20 (gj)). */
  readonly topDrawn: boolean;
}

function TimelineList({
  timeline,
  unreadAfter,
  focusTarget,
  jumpRequest,
}: {
  timeline: Timeline;
  unreadAfter: bigint | undefined;
  focusTarget: boolean;
  jumpRequest: number;
}) {
  const t = useT(timelineMessages);
  const self = useSelfId();
  const offline = useConnectionState() !== 'online';
  // Read once here and handed to the rows: a row holds no subscription of its own.
  const m3 = useFeatureLevel() >= FEATURE_LEVEL_M3;
  const failures = useOperationFailures(timeline.conversationId);
  const virtuoso = useRef<VirtuosoHandle>(null);
  const scroller = useRef<HTMLElement | null>(null);
  // The list's scroller before the list reports it (it does in a later effect).
  const frame = useRef<HTMLDivElement>(null);
  const { entries, firstItemIndex, placement, jump, hasNewer } = timeline;

  // ---- Where the list opens: the placement's row (a jump's target, the first unread message)
  // or the newest row. A new placement is another stretch of the conversation: the list starts
  // again (keyed by the epoch).
  const firstUnreadKey = useMemo(() => {
    if (unreadAfter === undefined) return undefined;
    return entries.find(
      (entry) => entry.kind === 'message' && !entry.own && entry.message.seq > unreadAfter,
    )?.key;
  }, [entries, unreadAfter]);
  const placedIndex =
    placement.key === undefined ? -1 : entries.findIndex((entry) => entry.key === placement.key);
  // The jump's target is marked ("aranan mesaj") only when its row is the message asked for: a
  // jump to a thread's reply shows the reply's root here, unmarked, and the thread panel marks the
  // reply (P20 (gy) 5). The mark stays after the jump ended at the newest messages (a centred
  // placement is a jump's; `showLatest` and a new jump place the window anew).
  const [asked, setAsked] = useState<{ readonly key: string; readonly seq: bigint }>();
  if (
    jump?.state === 'shown' &&
    jump.key !== undefined &&
    (asked?.key !== jump.key || asked.seq !== jump.seq)
  )
    setAsked({ key: jump.key, seq: jump.seq });
  const target =
    jump?.state === 'shown'
      ? jump
      : jump === undefined && placement.align === 'center' && asked?.key === placement.key
        ? asked
        : undefined;
  const targetEntry =
    target?.key === undefined ? undefined : entries.find((entry) => entry.key === target.key);
  const highlight =
    targetEntry?.kind === 'message' && targetEntry.message.seq === target?.seq
      ? targetEntry.key
      : undefined;

  // ---- A revisit (m3-web-switch3): the list mounts from the sizes it measured when the
  // conversation was left (`keptList.ts`), so its first frame draws the newest rows at their place;
  // without them it measures first, which costs about three frames. Taken once, for the first
  // placement only; anything that makes the sizes doubtful takes the first open's path.
  const inputs: RowInputs = { firstUnreadKey, highlight, m3, offline, failures };
  const [restore, setRestore] = useState(() =>
    LIST_SETTINGS.keepSizes && placement.key === undefined && jump === undefined
      ? restoredState(timeline.listState?.current, entries, inputs, placement.epoch)
      : undefined,
  );
  const restoring = restore?.epoch === placement.epoch ? restore : undefined;
  // A list mounted from kept sizes is another list than one that measures (see below).
  const listKey = restoring === undefined ? String(placement.epoch) : `${String(placement.epoch)}k`;

  // ---- A placement without kept sizes (m3-web-open): a first open, a jump, back to the newest.
  // The list would keep itself hidden until it stood at its start position (four frames, a scroll,
  // then a settle timer of 150 ms). Instead the rows around where it opens are drawn once in a box
  // like the list's, outside its paint (`MEASURE_STYLE`, replaced in the same step), measured,
  // and the list mounts from those sizes as a revisit does: placed by us at `anchor` in its first
  // resize observation, before the frame is painted. More rows are drawn when those do not cover
  // the screen. Without a layout (no box height) the list measures itself as before.
  const anchor: Anchor =
    placedIndex >= 0
      ? { index: placedIndex, align: placement.align }
      : { index: entries.length - 1, align: 'end' };
  const [measure, setMeasure] = useState<{
    readonly epoch: number;
    readonly from: number;
    readonly to: number;
    readonly done?: true;
  }>();
  const measures =
    LIST_SETTINGS.keepSizes &&
    restoring === undefined &&
    entries.length > 0 &&
    typeof ResizeObserver !== 'undefined';
  if (measures && measure?.epoch !== placement.epoch)
    setMeasure({ epoch: placement.epoch, ...firstStretch(entries.length, anchor, MEASURE_ROWS) });
  const measuring =
    measures && measure?.epoch === placement.epoch && measure.done !== true ? measure : undefined;
  const measureBox = useRef<HTMLDivElement>(null);
  const listMounted = measuring === undefined;
  const shown = useRef<{ box: string; inputs: RowInputs; entries: readonly TimelineEntry[] }>({
    box: '',
    inputs,
    entries,
  });
  useEffect(() => {
    shown.current.inputs = inputs;
    shown.current.entries = entries;
  });
  // The box the rows were last laid out in, kept by a resize observer of the list's box and of
  // its header (whose height follows the text size), so it is read only when one of them changes
  // size, never in the frames of a scroll.
  //
  // A list mounted from kept sizes draws each row first as a box of its kept size, and is placed
  // at its end in the first callback after the list learned its own height (its observer is
  // older and runs just before in the same step; the rows' box is observed too until then); only
  // then are the rows drawn, where they will be shown. All before that frame is painted. Drawing
  // the rows at the top first would cost as much again, and a row whose size was not kept would
  // change the list's height under the placement.
  //
  // The same observer keeps a reader who is at the list's end there when the rows grow under
  // them (m5-timeline-open-race). Rows are measured once, as they are drawn then; a part that
  // comes later makes a row taller (a call card's "call back", drawn once the calls' chunk and
  // state are there, adds a line to every card). The list keeps its scroll position on a growth
  // and follows only a new row, so the end it was placed at would move below the screen with the
  // newest message on it. The rows' box is observed for good: a callback comes only when the
  // content's height changes, and reads what the step's layout already holds. A list placed at
  // its first unread message or a jump's target follows only as far as that row stays on screen.
  const fromKept = restoring !== undefined;
  const [placing, setPlacing] = useState(fromKept);
  const placingNow = useRef(placing);
  // Where the list mounted from sizes is placed: read by its first observation.
  const placeAt = useRef<Restore>(undefined);
  useLayoutEffect(() => {
    placeAt.current = restoring;
  });
  useLayoutEffect(() => {
    if (measuring === undefined) return;
    const element = measureBox.current;
    const finish = (sizes?: Restore): void => {
      setMeasure({ ...measuring, done: true });
      if (sizes === undefined) return;
      setRestore(sizes);
      setPlacing(true);
    };
    // No layout (a box without height): the list measures itself.
    if (element === null || element.clientHeight === 0) {
      finish();
      return;
    }
    const sizes = [...element.querySelectorAll<HTMLElement>('[data-measure-row]')].map((row) =>
      Math.round(row.getBoundingClientRect().height),
    );
    const edge = (selector: string): number =>
      element.querySelector<HTMLElement>(selector)?.offsetHeight ?? 0;
    const frame = {
      header: edge('[data-measure-header]'),
      footer: edge('[data-measure-footer]'),
      height: element.clientHeight,
    };
    const measured = { from: measuring.from, to: measuring.to, sizes };
    const wider = stillToMeasure(measured, entries.length, anchor, frame, DEFAULT_ROW_HEIGHT);
    if (wider !== undefined) {
      setMeasure({ epoch: measuring.epoch, ...wider });
      return;
    }
    finish({
      epoch: measuring.epoch,
      state: { ranges: rangesOf(measured, entries.length, DEFAULT_ROW_HEIGHT), scrollTop: 0 },
      box: boxOf(element),
      anchor,
    });
    // Once per stretch drawn: the rows and the anchor are those of that render.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [measuring?.epoch, measuring?.from, measuring?.to]);
  // Read by the observer below: a window that does not reach the newest message is not followed
  // to its end (as `followOutput`).
  const followsEnd = useRef(!hasNewer);
  // The row a placement not at the end put on screen (the first unread message, a jump's target).
  const placedKey = useRef<string>(undefined);
  useLayoutEffect(() => {
    followsEnd.current = !hasNewer;
    placedKey.current = placedIndex >= 0 ? placement.key : undefined;
  });
  useLayoutEffect(() => {
    // A list mounted from sizes is placed by its first observation. A list that measures itself
    // (no layout to measure in, or a new placement before this one was placed) has nothing to
    // place: what it reports is the reader's from its first callback.
    placingNow.current = fromKept;
    const element = scrollerIn(frame.current);
    if (element === null || typeof ResizeObserver === 'undefined') return;
    const feed = element.querySelector('[role="feed"]');
    // The content's height at the last callback, from the placement on: where the list's end was
    // before a growth.
    let height: number | undefined;
    // The list reads its position from the scroll event and draws for it at once (it renders
    // synchronously there); the browser's own event would come only in the next frame.
    const moveTo = (top: number): void => {
      element.scrollTop = top;
      element.dispatchEvent(new Event('scroll'));
    };
    // To the new end, but not past the top of the row the list was placed at while that row is
    // still on screen: where the person landed (the first unread message, a jump's target) stays
    // in view (M3's rule). The list then stands above its end and says so; the rows it holds are
    // below. Read only on a growth, from the layout the callback's step already holds. The row of
    // an editor someone is typing in stays in view the same way.
    const follow = (end: number): void => {
      const key = placedKey.current;
      const typed = typedRow(feed);
      // Row keys are message ids and client ids: nothing in them needs escaping.
      const row =
        typed ?? (key === undefined ? null : (feed?.querySelector(`[data-row="${key}"]`) ?? null));
      let top = end;
      if (row !== null) {
        const rowTop =
          row.getBoundingClientRect().top - element.getBoundingClientRect().top + element.scrollTop;
        if (rowTop >= element.scrollTop) top = Math.min(end, rowTop);
        else if (typed !== null) return;
      }
      if (top > element.scrollTop) moveTo(top);
    };
    const observer = new ResizeObserver((observed) => {
      // The box: only when the list's box or its header changed (the rows' box changes while
      // the reader scrolls through history, and reading the box would cost a style read then).
      if (observed.some((entry) => entry.target !== feed)) {
        const own = observed.find((entry) => entry.target === element)?.borderBoxSize.at(0);
        shown.current.box = boxOf(element, own?.inlineSize);
      }
      if (placingNow.current) {
        if (element.querySelector('[data-kept-size]') === null) return;
        placingNow.current = false;
        // Read before the move: the layout is clean here (`placedTop` reads the same value from
        // it), and the move renders the new range at once, which would dirty it. The kept-size
        // boxes give the content its height wherever the list stands; a row drawn taller than its
        // measured box is a growth the next callback sees.
        height = element.scrollHeight;
        moveTo(placedTop(element, feed, placeAt.current));
        flushSync(() => {
          setPlacing(false);
        });
        return;
      }
      // Only a list placed here: one that measures itself places itself over several frames.
      if (height === undefined) return;
      const before = height;
      height = element.scrollHeight;
      // At the end before the rows grew (within the list's own bottom threshold): still there.
      if (
        height > before &&
        followsEnd.current &&
        element.scrollTop + element.clientHeight >= before - AT_BOTTOM_THRESHOLD
      )
        follow(height - element.clientHeight);
    });
    observer.observe(element);
    const header = element.querySelector('[data-history-header]');
    if (header !== null) observer.observe(header);
    if (feed !== null) observer.observe(feed);
    return () => {
      observer.disconnect();
    };
    // `fromKept` changes only with `listKey`; the list is mounted once nothing is measured.
  }, [listKey, fromKept, listMounted]);
  const listState = timeline.listState;
  useLayoutEffect(() => {
    // Taken: a later list of this window uses only what this one leaves.
    clearKept(listState);
    // Read when the list is left, not now: the latest handle and the latest rows.
    const list = virtuoso;
    const latest = shown;
    return () => {
      // Left: the sizes go with the window. The list's handle is still there (its own cleanup
      // runs after this one) and answers at once.
      const handle = list.current;
      const { box, inputs: last, entries: rows } = latest.current;
      if (handle === null || box === '' || listState === undefined) return;
      handle.getState((state) => {
        keepList(listState, new KeptList(rows, state.ranges, last, pageLook(), box));
      });
    };
  }, [listState]);
  useLayoutEffect(() => {
    if (restoring === undefined) return;
    const element = scrollerIn(frame.current);
    if (element === null || boxOf(element) !== restoring.box) {
      // Another width or text size: the list measures as a first open does (a new list, in this
      // same commit, before any paint).
      placingNow.current = false;
      setPlacing(false);
      setRestore(undefined);
    }
    // The restore is for the list's first mount only.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // ---- Following new messages, the "new messages" button.
  const [atBottom, setAtBottom] = useState(true);
  const [bottomSeq, setBottomSeq] = useState<bigint>(() => newestSeq(entries));
  const unseen = useMemo(() => {
    if (atBottom || hasNewer) return 0;
    let count = 0;
    for (const entry of entries)
      if (entry.kind === 'message' && !entry.own && entry.message.seq > bottomSeq) count += 1;
    return count;
  }, [atBottom, hasNewer, entries, bottomSeq]);
  // An own send just appended: follow it even when scrolled up (the user wrote it).
  const tail = entries.at(-1);
  const tailSend = tail?.kind === 'pending' ? tail.key : undefined;
  const followedSend = useRef(tailSend);
  const followOutput = (bottom: boolean): 'auto' | false => {
    if (hasNewer) return false;
    if (tailSend !== undefined && tailSend !== followedSend.current) {
      followedSend.current = tailSend;
      return 'auto';
    }
    return bottom ? 'auto' : false;
  };

  // Someone typing in a row's editor is not taken away from it: the list follows only as far as the
  // row stays (`follow` above), until the reader is at the end again. Given to the list as `false`,
  // not as an answer of the function: given one, the list also goes to its end when the rows grow.
  // Read in each render (a new message makes one), so it needs no subscription.
  const typing = useSyncExternalStore(never, () => typedRow(frame.current) !== null);
  const [held, setHeld] = useState(false);
  if (typing ? !held : held && atBottom) setHeld(typing);
  // The list's last follow, from before the hold, is not over yet: it scrolls to its target again
  // at each change of the rows that comes within 150 ms of the last one, so quick messages would
  // take it to its end all the same, past the row. Its target becomes the row's top: the end while
  // the row is still below that, and never further.
  useLayoutEffect(() => {
    if (!held || !atBottom) return;
    const key = typedRow(frame.current)?.getAttribute('data-row');
    const index = entries.findIndex((entry) => entry.key === key);
    if (index >= 0) virtuoso.current?.scrollToIndex({ index, align: 'start', behavior: 'auto' });
    // Once, when the hold begins.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [held]);

  // A jump ends here too (the address then drops its `seq`, see OpenTimeline).
  const goToLatest = (): void => {
    if (hasNewer || jump !== undefined) timeline.showLatest();
    else virtuoso.current?.scrollToIndex({ index: 'LAST', align: 'end', behavior: 'auto' });
  };

  // ---- What was seen: the lowest fully visible row's `seq`, while the page is readable (the
  // window ignores it while a jump is shown, until the newest message is seen). Read once the list is still: reading row boxes
  // while it scrolls would force a layout in every frame (measured: the largest script cost of a
  // fast scroll under 4x throttling).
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

  // ---- Whether the window's first row is drawn (P20 (gj)). The marker above the rows is always
  // in the DOM, so a screen reader would read it right before the first drawn row, whatever row
  // that is: it is exposed only while the first row is drawn. Kept as the drawn first index when
  // it is the window's first (with the list's epoch), so the state changes only at the top while
  // scrolling, and a prepend (a lower `firstItemIndex`) hides the marker until the new first row
  // is drawn.
  const [drawnTop, setDrawnTop] = useState<{ readonly epoch: number; readonly index: number }>();
  const topDrawn = drawnTop?.epoch === placement.epoch && drawnTop.index === firstItemIndex;
  const onDrawnStart = (startIndex: number): void => {
    const top = startIndex === firstItemIndex;
    if (top === topDrawn) return;
    setDrawnTop(top ? { epoch: placement.epoch, index: startIndex } : undefined);
  };

  // ---- Keyboard: one tab stop, arrows move between messages (the kit's list movement).
  // No row is active until the list gets the focus (the newest one then): before that the list
  // itself is the tab stop, and a new message changes nothing the rows read.
  const [activeKey, setActiveKey] = useState<string>();
  const activeIndex =
    activeKey === undefined ? -1 : entries.findIndex((entry) => entry.key === activeKey);
  const currentEntries = useRef(entries);
  useEffect(() => {
    currentEntries.current = entries;
  });
  const navigation = useListNavigation({
    count: entries.length,
    activeIndex,
    // The entries as they are when the row is focused: a row's handler may come from a render
    // before older rows were prepended (its index then means another row in that render's list).
    onActiveIndexChange: (index) => {
      setActiveKey(currentEntries.current.at(index)?.key);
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
      getItemProps: (index: number) =>
        atIndex(latestNavigation.current.getItemProps(index), index, activeIndex),
      activeIndex,
    }),
    // Rows re-render when the active row moves or the window changes at the top (their index).
    // eslint-disable-next-line react-hooks/exhaustive-deps -- the latest navigation is read through the ref
    [activeIndex, firstItemIndex],
  );

  // A shown jump's target becomes the list's tab stop, and takes the focus once (P20 (gb)): every
  // jump comes from the user's own navigation (a `seq` in the address), but the focus is never
  // taken from a field or a dialog (`mayTakeFocus`).
  // A link followed again to the same target (`jumpRequest`) is another request: tab stop and
  // focus again.
  const shownKey = jump?.state === 'shown' ? jump.key : undefined;
  const shownFor = shownKey === undefined ? undefined : `${String(jumpRequest)}:${shownKey}`;
  const [tabStopFor, setTabStopFor] = useState<string>();
  if (shownKey !== undefined && shownFor !== tabStopFor) {
    setTabStopFor(shownFor);
    setActiveKey(shownKey);
  }
  const focusedJump = useRef<string>(undefined);
  useEffect(() => {
    if (shownKey === undefined || !focusTarget || focusedJump.current === shownFor) return;
    focusedJump.current = shownFor;
    // Not cancelled when the jump ends: in a short conversation it ends within a few frames.
    focusRowWhenDrawn(() => scroller.current, shownKey);
  }, [shownKey, shownFor, focusTarget]);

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
    topDrawn,
  };

  if (entries.length === 0)
    return timeline.loadingOlder || hasNewer ? (
      <div className="flex h-full items-center justify-center" aria-busy>
        <Spinner label={t('conversationLoading')} />
      </div>
    ) : (
      <div className="flex h-full items-center justify-center p-6 text-fg-muted">
        <p>{t('emptyConversation')}</p>
      </div>
    );

  /** A row of the list (and of the stretch measured off screen) at `position` in `entries`. */
  function drawRow(entry: TimelineEntry, position: number) {
    const grouping = groupingOf(entry, position > 0 ? entries.at(position - 1) : undefined, self);
    return (
      <MessageRow
        entry={entry}
        continued={grouping.continued}
        newDay={grouping.newDay}
        index={position}
        self={self}
        firstUnread={entry.key === firstUnreadKey}
        highlighted={entry.key === highlight}
        offline={offline && queued(entry)}
        m3={m3}
        failure={failureOf(failures, entry)}
      />
    );
  }

  const notice =
    jump === undefined
      ? undefined
      : jump.state === 'loading'
        ? 'jumpLoading'
        : jump.state === 'shown'
          ? 'jumpShown'
          : jump.state === 'notFound'
            ? 'jumpNotFound'
            : 'jumpOffline';

  return (
    <div ref={frame} className="relative flex h-full min-h-0 flex-col">
      {notice === undefined || jump === undefined ? null : (
        <div className="border-b border-line p-2">
          <Banner
            tone={jump.state === 'notFound' || jump.state === 'failed' ? 'warning' : 'info'}
            action={
              <div className="flex flex-wrap gap-2">
                {jump.state === 'failed' ? (
                  <Button
                    size="sm"
                    variant="secondary"
                    onClick={() => {
                      timeline.jumpTo(jump.seq);
                    }}
                  >
                    {t('historyRetry')}
                  </Button>
                ) : null}
                <Button size="sm" variant="secondary" onClick={goToLatest}>
                  {t('jumpToLatest')}
                </Button>
              </div>
            }
          >
            {t(notice)}
          </Banner>
        </div>
      )}
      <RowNavigation value={rowNavigation}>
        {measuring !== undefined ? (
          <div
            ref={measureBox}
            aria-hidden
            inert
            className="min-h-0 flex-1"
            style={MEASURE_STYLE}
            data-measuring=""
          >
            <div data-measure-header="" className="h-(--yk-size-control-lg)" />
            {entries.slice(measuring.from, measuring.to + 1).map((entry, offset) => (
              <div key={entry.key} data-measure-row="" style={{ overflowAnchor: 'none' }}>
                {drawRow(entry, measuring.from + offset)}
              </div>
            ))}
            <div data-measure-footer="" className={hasNewer ? 'h-(--yk-size-control-lg)' : 'h-2'} />
          </div>
        ) : (
          <Virtuoso<TimelineEntry, ListContext>
            key={listKey}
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
            {...(restoring === undefined
              ? {
                  initialTopMostItemIndex:
                    placedIndex >= 0
                      ? { index: placedIndex, align: placement.align }
                      : { index: 'LAST', align: 'end' },
                }
              : { restoreStateFrom: restoring.state })}
            computeItemKey={(_index, entry) => entry.key}
            followOutput={held && tailSend === undefined ? false : followOutput}
            atBottomStateChange={(bottom) => {
              // Before a list mounted from kept sizes is placed, it stands at its top for a moment
              // that is never painted: what it reports then is not the reader's.
              if (placingNow.current) return;
              setAtBottom(bottom);
              if (!bottom) setBottomSeq(newestSeq(entries));
              reportSeen();
            }}
            atBottomThreshold={AT_BOTTOM_THRESHOLD}
            rangeChanged={(range) => {
              if (placingNow.current) return;
              timeline.setVisibleRange(range.startIndex, range.endIndex);
              onDrawnStart(range.startIndex);
              reportSeen();
              // Older pages come while the reader is still some rows below the window's top: the
              // rows they add are above the rendered range, so the list keeps the reader's place
              // without a correction on screen. Newer pages likewise while some rows above the end.
              if (
                range.startIndex - firstItemIndex < LIST_SETTINGS.prefetchRows &&
                timeline.hasOlder &&
                !timeline.olderFailed
              )
                timeline.loadOlder();
              if (
                hasNewer &&
                !timeline.newerFailed &&
                firstItemIndex + entries.length - 1 - range.endIndex < LIST_SETTINGS.prefetchRows
              )
                timeline.loadNewer();
            }}
            startReached={() => {
              if (placingNow.current) return;
              if (timeline.hasOlder && !timeline.olderFailed) timeline.loadOlder();
            }}
            endReached={() => {
              if (hasNewer && !timeline.newerFailed) timeline.loadNewer();
            }}
            components={COMPONENTS}
            itemContent={(index, entry) => {
              const position = index - firstItemIndex;
              if (placing && restoring !== undefined)
                return (
                  <div
                    data-kept-size=""
                    aria-hidden
                    style={{ height: keptSize(restoring.state, position, DEFAULT_ROW_HEIGHT) }}
                  />
                );
              return drawRow(entry, position);
            }}
            {...LIST_SETTINGS.list}
          />
        )}
      </RowNavigation>
      {/* Mounted also at the newest messages, where it draws nothing: it keeps the unread count
          the reader was last there with. */}
      <LatestButton
        conversationId={timeline.conversationId}
        unseen={unseen}
        atNewest={atBottom && !hasNewer}
        hasNewer={hasNewer}
        onClick={goToLatest}
      />
    </div>
  );
}

/**
 * The way to the newest messages while the reader is away from them: "N yeni mesaj" with the
 * count of others' messages below the reader when the window holds them, "Yeni mesajlar var" when
 * it does not reach the newest message (after a jump, in a long conversation; P20 (gm)) and the
 * conversation's unread count grew since (its messages, not replies or the user's own), "En yeni
 * mesajlara git" otherwise. A component of its own: only it follows the conversation's view.
 */
function LatestButton({
  conversationId,
  unseen,
  atNewest,
  hasNewer,
  onClick,
}: {
  readonly conversationId: string;
  readonly unseen: number;
  readonly atNewest: boolean;
  readonly hasNewer: boolean;
  readonly onClick: () => void;
}) {
  const t = useT(timelineMessages);
  const unread = useConversation(conversationId)?.unread ?? 0n;
  // The unread count the reader was last at the newest messages with, lowered as they read on:
  // a count above it is a message that arrived since. Not taken while scrolled up: the messages
  // the engine stores before the window learns that it no longer reaches the newest one (a
  // skipped gap) count as arrived.
  const [base, setBase] = useState(unread);
  if (atNewest ? unread !== base : unread < base) setBase(unread);
  // Once seen, the arrival holds until the window reaches the newest message: a row read after
  // it lowers the count again, but the new message is still not seen.
  const [latched, setLatched] = useState(false);
  const rising = hasNewer && unread > base;
  if (rising && !latched) setLatched(true);
  else if (!hasNewer && latched) setLatched(false);
  const arrived = hasNewer && (latched || rising);
  useEffect(() => {
    if (arrived) announce(t('newMessagesUnknown'));
  }, [arrived, t]);
  if (atNewest) return null;
  return (
    <div className="pointer-events-none absolute inset-x-0 bottom-3 flex justify-center">
      <Button
        size="sm"
        variant={unseen > 0 || arrived ? 'primary' : 'secondary'}
        className="pointer-events-auto shadow-popover"
        onClick={onClick}
      >
        <ArrowDown aria-hidden className="size-(--yk-size-icon-sm)" />
        {arrived ? t('newMessagesUnknown') : t('newMessagesButton', { count: unseen })}
      </Button>
    </div>
  );
}

function newestSeq(entries: readonly TimelineEntry[]): bigint {
  for (let index = entries.length - 1; index >= 0; index -= 1) {
    const entry = entries.at(index);
    if (entry?.kind === 'message') return entry.message.seq;
  }
  return 0n;
}

/**
 * Where a list mounted from sizes is placed in its first observation: at its end on a revisit and
 * at the newest message, else at the placement's row ({@link anchoredTop}) with the list's own
 * header and footer.
 */
function placedTop(element: HTMLElement, feed: Element | null, at: Restore | undefined): number {
  const end = element.scrollHeight - element.clientHeight;
  if (at === undefined || at.anchor.align === 'end' || feed === null) return end;
  const ranges = at.state.ranges;
  const count = (ranges.at(-1)?.endIndex ?? -1) + 1;
  const list = feed.getBoundingClientRect();
  const header = list.top - element.getBoundingClientRect().top + element.scrollTop;
  return anchoredTop((index) => keptSize(at.state, index, DEFAULT_ROW_HEIGHT), count, at.anchor, {
    header,
    footer: Math.max(0, element.scrollHeight - header - list.height),
    height: element.clientHeight,
  });
}

/** No subscription (`useSyncExternalStore`): the value is read when the list renders. */
const never = () => () => undefined;

function scrollerIn(frame: HTMLElement | null): HTMLElement | null {
  return frame?.querySelector<HTMLElement>('[data-virtuoso-scroller]') ?? null;
}

/** The kept list is taken (module-level: a value the hooks hand out is written outside render). */
function clearKept(listState: { current: unknown } | undefined): void {
  if (listState !== undefined) listState.current = undefined;
}

function keepList(listState: { current: unknown }, list: KeptList): void {
  listState.current = list;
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
  const { timeline, topDrawn } = context;
  // One height in every state: a header that grows or shrinks would move the rows below it.
  return (
    <div
      data-history-header=""
      className="flex h-(--yk-size-control-lg) items-center justify-center gap-2 px-4 text-xs text-fg-muted"
    >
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
        // Read only while the conversation's first row is drawn (P20 (gj)): otherwise it would be
        // heard right before a later row, which would pass for the first message.
        <span aria-hidden={!topDrawn}>{t('historyStart')}</span>
      )}
    </div>
  );
}

function Footer({ context }: { context: ListContext }) {
  const t = useT(timelineMessages);
  const { timeline } = context;
  if (!timeline.hasNewer) return <div className="h-2" />;
  // Below a window that does not reach the newest messages: one height in every state.
  return (
    <div className="flex h-(--yk-size-control-lg) items-center justify-center gap-2 px-4 text-xs text-fg-muted">
      {timeline.newerFailed ? (
        <>
          <span>{t('newerFailed')}</span>
          <Button
            size="sm"
            variant="ghost"
            onClick={() => {
              timeline.loadNewer();
            }}
          >
            {t('historyRetry')}
          </Button>
        </>
      ) : timeline.loadingNewer ? (
        <Spinner size="sm" label={t('newerLoading')} />
      ) : null}
    </div>
  );
}

const COMPONENTS = {
  List: FeedList,
  Header: HistoryHeader,
  Footer,
} as const;
