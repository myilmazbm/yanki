import { FEATURE_LEVEL_M3 } from '@yanki/core';
import { useEffect, useMemo, useRef, useState } from 'react';
import {
  useConnectionState,
  useFeatureLevel,
  useOperationFailures,
  useSelfId,
} from '../../data/index.ts';
import type { TimelineEntry } from '../../data/index.ts';
import { useListNavigation } from '../../ui/index.ts';
import { atIndex, MessageRow, RowNavigation } from './MessageRow.tsx';
import { failureOf, groupingOf, queued } from './rows.ts';
import { focusRowWhenDrawn } from './target.ts';

/**
 * A short list of messages drawn with the timeline's rows, without a virtual list: the thread
 * panel's root and replies. One tab stop; the arrow, Page, Home and End keys move between
 * messages (the kit's list movement), Tab goes into the active message's controls. The parts other
 * features draw in a row come from the surrounding `MessageSlotsContext` (the shell's).
 */
export function MessageList({
  entries,
  label,
  target,
}: {
  readonly entries: readonly TimelineEntry[];
  readonly label: string;
  /**
   * The row a jump asked for (a search hit or an Activity item in a reply, P20 (gb)): marked as the
   * timeline marks its target, the list's tab stop, brought on screen, and given the focus when
   * `focus` (never from a field or a dialog); a new `request` does so again for the same row.
   */
  readonly target?:
    { readonly key: string; readonly focus: boolean; readonly request: number } | undefined;
}) {
  const self = useSelfId();
  const offline = useConnectionState() !== 'online';
  // Read once here and handed to the rows: a row holds no subscription of its own.
  const m3 = useFeatureLevel() >= FEATURE_LEVEL_M3;
  const first = entries.at(0);
  const failures = useOperationFailures(
    first === undefined
      ? ''
      : first.kind === 'message'
        ? first.message.conversationId
        : first.entry.conversationId,
  );
  const [activeKey, setActiveKey] = useState<string>();
  const targetKey =
    target !== undefined && entries.some((entry) => entry.key === target.key)
      ? target.key
      : undefined;
  const [tabStopFor, setTabStopFor] = useState<string>();
  if (targetKey !== undefined && targetKey !== tabStopFor) {
    setTabStopFor(targetKey);
    setActiveKey(targetKey);
  }
  const feed = useRef<HTMLDivElement | null>(null);
  const focusTarget = target?.focus === true;
  const request = target?.request;
  useEffect(() => {
    if (targetKey === undefined) return;
    focusRowWhenDrawn(() => feed.current, targetKey, { focus: focusTarget, scroll: true });
  }, [targetKey, focusTarget, request]);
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
  });
  const latest = useRef(navigation);
  useEffect(() => {
    latest.current = navigation;
  });
  const rowNavigation = useMemo(
    () => ({
      getItemProps: (index: number) =>
        atIndex(latest.current.getItemProps(index), index, activeIndex),
      activeIndex,
    }),
    [activeIndex],
  );
  const listProps = navigation.getListProps();
  return (
    <RowNavigation value={rowNavigation}>
      {/* The kit's list movement: the feed is the tab stop and takes the arrow keys (P16 (d)). */}
      {/* eslint-disable-next-line jsx-a11y/no-noninteractive-element-interactions -- see above */}
      <div
        role="feed"
        aria-label={label}
        ref={(element) => {
          feed.current = element;
          listProps.ref(element);
        }}
        onFocus={(event) => {
          if (activeIndex < 0 && event.target === event.currentTarget) {
            const newest = entries.at(-1)?.key;
            if (newest !== undefined) setActiveKey(newest);
          }
          listProps.onFocus(event);
        }}
        onKeyDown={navigation.onKeyDown}
        className="outline-none focus-visible:outline-solid"
      >
        {entries.map((entry, index) => {
          const grouping = groupingOf(entry, index > 0 ? entries.at(index - 1) : undefined, self);
          return (
            <MessageRow
              key={entry.key}
              entry={entry}
              continued={grouping.continued}
              newDay={grouping.newDay}
              index={index}
              self={self}
              firstUnread={false}
              highlighted={entry.key === targetKey}
              offline={offline && queued(entry)}
              m3={m3}
              failure={failureOf(failures, entry)}
            />
          );
        })}
      </div>
    </RowNavigation>
  );
}
