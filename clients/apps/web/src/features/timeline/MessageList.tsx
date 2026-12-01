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
import { MessageRow, RowNavigation } from './MessageRow.tsx';
import { failureOf, groupingOf, queued } from './rows.ts';

/**
 * A short list of messages drawn with the timeline's rows, without a virtual list: the thread
 * panel's root and replies. One tab stop; the arrow, Page, Home and End keys move between
 * messages (the kit's list movement), Tab goes into the active message's controls. The parts other
 * features draw in a row come from the surrounding `MessageSlotsContext` (the shell's).
 */
export function MessageList({
  entries,
  label,
}: {
  readonly entries: readonly TimelineEntry[];
  readonly label: string;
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
  const activeIndex =
    activeKey === undefined ? -1 : entries.findIndex((entry) => entry.key === activeKey);
  const navigation = useListNavigation({
    count: entries.length,
    activeIndex,
    onActiveIndexChange: (index) => {
      setActiveKey(entries.at(index)?.key);
    },
  });
  const latest = useRef(navigation);
  useEffect(() => {
    latest.current = navigation;
  });
  const rowNavigation = useMemo(
    () => ({
      getItemProps: (index: number) => latest.current.getItemProps(index),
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
        ref={(element) => listProps.ref(element)}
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
              highlighted={false}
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
