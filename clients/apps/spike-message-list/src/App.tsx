import { memo, useCallback, useMemo, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { Virtuoso } from 'react-virtuoso';
import type { VirtuosoHandle } from 'react-virtuoso';
import type { Item, MessageItem, Sender } from './messages.ts';
import type { ListSettings } from './settings.ts';

/** Virtuoso wants a positive firstItemIndex with room to decrease on every prepend. */
const FIRST_INDEX_BASE = 1_000_000_000;
export const PREPEND_PAGE = 50;

/** Imperative surface the harness drives; filled in by the mounted list. */
export interface ListBridge {
  handle: VirtuosoHandle | null;
  scroller: HTMLElement | null;
  items: () => readonly Item[];
  prepend: (count: number) => number;
  append: (message: MessageItem) => void;
  autoPrepend: boolean;
  prepends: number;
  /** performance.now() of each prepend, for lining up with frame data. */
  prependTimes: number[];
}

interface DayRowProps {
  readonly label: string;
}

function DayRowPlain({ label }: DayRowProps): ReactNode {
  return <div className="day">{label}</div>;
}

interface MessageRowProps {
  readonly item: MessageItem;
  readonly sender: Sender;
}

function MessageRowPlain({ item, sender }: MessageRowProps): ReactNode {
  return (
    <div className={item.continuation ? 'msg cont' : 'msg'} data-id={item.id}>
      {item.continuation ? (
        <div className="gutter">{item.time}</div>
      ) : (
        <div className="avatar" style={{ background: `hsl(${String(sender.hue)} 55% 42%)` }}>
          {sender.initials}
        </div>
      )}
      <div className="body">
        {item.continuation ? null : (
          <div className="head">
            <span className="name">{sender.name}</span>
            <span className="time">{item.time}</span>
          </div>
        )}
        <div className="text">{item.text}</div>
        {item.image === null ? null : (
          <div className="image" style={{ width: item.image.width, height: item.image.height }} />
        )}
      </div>
    </div>
  );
}

const DayRowMemo = memo(DayRowPlain);
const MessageRowMemo = memo(MessageRowPlain);

/** Rough row height from content, for `heightEstimates`. Line height is 14px * 1.45. */
function estimateHeight(item: Item, charsPerLine: number): number {
  if (item.kind === 'day') return 37;
  let lines = 0;
  for (const paragraph of item.text.split('\n')) {
    lines += Math.max(1, Math.ceil(paragraph.length / charsPerLine));
  }
  const header = item.continuation ? 0 : 20;
  const padding = item.continuation ? 2 : 8;
  const image = item.image === null ? 0 : item.image.height + 4;
  return Math.max(item.continuation ? 0 : 40, header + lines * 20.3 + image) + padding;
}

export interface AppProps {
  readonly settings: ListSettings;
  readonly senders: readonly Sender[];
  /** Whole generated history, oldest first. */
  readonly all: readonly Item[];
  /** Index into `all` where the initially loaded part starts. */
  readonly split: number;
  readonly bridge: ListBridge;
}

export function App({ settings, senders, all, split, bridge }: AppProps): ReactNode {
  const [state, setState] = useState(() => ({
    firstItemIndex: FIRST_INDEX_BASE,
    start: split,
    items: all.slice(split),
  }));
  const handle = useRef<VirtuosoHandle>(null);
  const stateRef = useRef(state);
  stateRef.current = state;

  const prepend = useCallback(
    (count: number): number => {
      const { start } = stateRef.current;
      const take = Math.min(count, start);
      if (take === 0) return 0;
      const next = {
        firstItemIndex: stateRef.current.firstItemIndex - take,
        start: start - take,
        items: [...all.slice(start - take, start), ...stateRef.current.items],
      };
      stateRef.current = next;
      setState(next);
      bridge.prepends++;
      bridge.prependTimes.push(performance.now());
      return take;
    },
    [all, bridge],
  );

  const append = useCallback((message: MessageItem): void => {
    const next = { ...stateRef.current, items: [...stateRef.current.items, message] };
    stateRef.current = next;
    setState(next);
  }, []);

  bridge.items = () => stateRef.current.items;
  bridge.prepend = prepend;
  bridge.append = append;

  const pending = useRef(false);
  const startReached = useCallback(() => {
    if (!bridge.autoPrepend || pending.current) return;
    pending.current = true;
    // A history page from the local cache arrives a little later, never synchronously.
    setTimeout(() => {
      pending.current = false;
      prepend(PREPEND_PAGE);
    }, 20);
  }, [bridge, prepend]);

  const setHandle = useCallback(
    (value: VirtuosoHandle | null) => {
      handle.current = value;
      bridge.handle = value;
    },
    [bridge],
  );
  const setScroller = useCallback(
    (element: HTMLElement | null | Window) => {
      bridge.scroller = element instanceof HTMLElement ? element : null;
    },
    [bridge],
  );

  const DayRow = settings.memo ? DayRowMemo : DayRowPlain;
  const MessageRow = settings.memo ? MessageRowMemo : MessageRowPlain;
  const itemContent = useCallback(
    (_index: number, item: Item): ReactNode => {
      if (item.kind === 'day') return <DayRow label={item.label} />;
      const sender = senders[item.senderId];
      if (sender === undefined) throw new Error(`unknown sender ${String(item.senderId)}`);
      return <MessageRow item={item} sender={sender} />;
    },
    [DayRow, MessageRow, senders],
  );

  // Estimates cover the loaded items only; they matter for the initial size tree.
  const heightEstimates = useMemo(() => {
    if (!settings.estimates) return undefined;
    const textWidth = window.innerWidth - 280 - 40 - 52;
    const charsPerLine = Math.max(20, Math.floor(textWidth / 7));
    return all.slice(split).map((item) => estimateHeight(item, charsPerLine));
  }, [settings.estimates, all, split]);

  return (
    <div className="shell">
      <aside className="sidebar" />
      <main className="main">
        <div className="header"># spike-c</div>
        <div className="list">
          <Virtuoso<Item>
            ref={setHandle}
            scrollerRef={setScroller}
            style={{ height: '100%' }}
            data={state.items}
            firstItemIndex={state.firstItemIndex}
            initialTopMostItemIndex={{ index: 'LAST', align: 'end' }}
            computeItemKey={(_index, item) => item.id}
            itemContent={itemContent}
            followOutput={(atBottom) => (atBottom ? 'auto' : false)}
            startReached={startReached}
            increaseViewportBy={settings.increaseViewportBy}
            overscan={settings.overscan}
            skipAnimationFrameInResizeObserver={settings.skipRaf}
            {...(settings.defaultItemHeight === undefined
              ? {}
              : { defaultItemHeight: settings.defaultItemHeight })}
            {...(heightEstimates === undefined ? {} : { heightEstimates })}
          />
        </div>
        <div className="composer">Composer</div>
      </main>
    </div>
  );
}
