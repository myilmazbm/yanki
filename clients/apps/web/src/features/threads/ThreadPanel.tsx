import { X } from 'lucide-react';
import { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import type { KeyboardEvent, ReactNode } from 'react';
import {
  useChatClient,
  useConversation,
  useConversationName,
  useM3Gate,
  useSelfId,
  useThread,
} from '../../data/index.ts';
import type { TimelineEntry } from '../../data/index.ts';
import { Banner, Button, IconButton, Spinner, useT } from '../../ui/index.ts';
import { threadPanelMessages } from './panel/messages.ts';

/** How far above its end the panel still counts as at the end (the timeline's threshold). */
const AT_END_THRESHOLD = 48;

export interface ThreadPanelProps {
  readonly conversationId: string;
  readonly rootId: string;
  /**
   * Counts the user's actions that opened a thread: each one, also for the thread already open,
   * takes the focus to the panel's heading (P20 (gk)).
   */
  readonly focusRequest?: number;
  /**
   * The `seq` of a reply a jump asked for (a search hit or an Activity item in a reply, P20 (gb)):
   * older pages are read until it is held, then it is marked and takes the focus. Kept while the
   * panel is open: the conversation's own jump drops the address's `seq` when it ends.
   */
  readonly targetSeq?: bigint | undefined;
  /** Counts the jumps: a link followed again brings its reply back into view. */
  readonly targetRequest?: number;
  readonly onClose: () => void;
  /**
   * Draws the root and the replies (the shell gives the timeline's message list); `target` is the
   * row a jump asked for.
   */
  readonly renderList: (
    entries: readonly TimelineEntry[],
    label: string,
    target: { readonly key: string; readonly focus: boolean; readonly request: number } | undefined,
  ) => ReactNode;
  /** The thread's writing field (the shell gives the composer with `parentId`). */
  readonly composer: ReactNode;
}

/**
 * The thread panel in the side pane (K3, "Thread (T1)"; loads when first opened): the root and
 * its replies, older replies on demand, and its own writing field, whose replies are sent with
 * their parent. It reads the thread's page when the device cannot show the thread as its summary
 * says (`useThread`), and it marks nothing as read: the read cursor belongs to the main timeline,
 * and nothing here moves the reader's place there. The route keeps it open (`?thread=`), so it
 * survives a reload. Escape (outside the field and the menus) closes it. It opens at the newest
 * replies (or at the reply a jump asked for) and follows new ones while the reader is at the end; an
 * own reply just sent is always brought into view.
 */
export default function ThreadPanel({
  conversationId,
  rootId,
  focusRequest = 0,
  targetSeq,
  targetRequest = 0,
  onClose,
  renderList,
  composer,
}: ThreadPanelProps) {
  const t = useT(threadPanelMessages);
  const self = useSelfId();
  const conversation = useConversation(conversationId);
  const name = useConversationName(conversation);
  const closed = useM3Gate() === 'closed';
  const thread = useThread(conversationId, rootId);
  const heading = useRef<HTMLHeadingElement>(null);
  const client = useChatClient();
  const scroller = useRef<HTMLDivElement>(null);
  const content = useRef<HTMLDivElement>(null);

  // Opening the panel (or another thread, or the same one again) takes the focus to its heading.
  // The list is a lazy part with a boundary of its own, so its loading does not hide the panel and
  // the focus stays (Escape closes the panel from the first open of a page).
  useEffect(() => {
    heading.current?.focus();
  }, [rootId, focusRequest]);

  const { root } = thread;
  const rootEntry = useMemo<TimelineEntry | undefined>(
    () =>
      root?.stored === undefined
        ? undefined
        : {
            kind: 'message',
            key: `r:${root.stored.id}`,
            view: root,
            message: root.stored,
            own: root.stored.senderId === self,
          },
    [root, self],
  );
  const entries = useMemo(
    () => (rootEntry === undefined ? thread.entries : [rootEntry, ...thread.entries]),
    [rootEntry, thread.entries],
  );

  // The reply a jump asked for: kept once given (the address's `seq` goes when the conversation's
  // jump ends); older replies are read until it is held or there is nothing older.
  const [target, setTarget] = useState(targetSeq);
  if (targetSeq !== undefined && targetSeq !== target) setTarget(targetSeq);
  const targetKey =
    target === undefined
      ? undefined
      : entries.find((entry) => entry.kind === 'message' && entry.message.seq === target)?.key;
  const { loaded, hasOlder, loading, failed, loadOlder } = thread;
  const lowest = thread.entries.find((entry) => entry.kind === 'message');
  const rootSeq = root?.stored?.seq;
  // Only a reply's `seq` is looked for: it is above the root's.
  const below =
    lowest?.kind === 'message' &&
    target !== undefined &&
    lowest.message.seq > target &&
    (rootSeq === undefined || target > rootSeq);
  useEffect(() => {
    if (targetKey === undefined && below && loaded && hasOlder && !loading && !failed) loadOlder();
  }, [targetKey, below, loaded, hasOlder, loading, failed, loadOlder]);

  // At the end, as the timeline: a reader who was at the end before the rows grew (or before the
  // panel's box shrank: the field below grew) still is. Nothing is drawn at first, so the panel
  // opens at its end however its parts arrive. A jump's target is placed by the list: from the
  // moment its row is drawn it counts as where the reader is. Someone typing in a row's editor is
  // not moved.
  const seen = useRef({ height: 0, box: 0 });
  const placed = useRef<string>(undefined);
  const settle = useRef<() => void>(() => undefined);
  useLayoutEffect(() => {
    settle.current = () => {
      const box = scroller.current;
      if (box === null) return;
      const before = seen.current;
      seen.current = { height: box.scrollHeight, box: box.clientHeight };
      if (targetKey !== undefined && placed.current !== targetKey) {
        if (box.querySelector(`[data-row="${CSS.escape(targetKey)}"]`) !== null)
          placed.current = targetKey;
        return;
      }
      const active = document.activeElement;
      if (active instanceof HTMLTextAreaElement && box.contains(active)) return;
      if (box.scrollTop + before.box >= before.height - AT_END_THRESHOLD)
        box.scrollTop = box.scrollHeight;
    };
    if (targetKey !== undefined && placed.current !== targetKey) settle.current();
  }, [targetKey]);
  useLayoutEffect(() => {
    const box = scroller.current;
    const rows = content.current;
    if (box === null || rows === null || typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(() => {
      settle.current();
    });
    observer.observe(box);
    observer.observe(rows);
    return () => {
      observer.disconnect();
    };
  }, []);
  // An own reply just sent: to the end, wherever the reader was. One that was already on its way
  // when the panel opened is not news.
  const tail = thread.entries.at(-1);
  const sent = tail?.kind === 'pending' ? tail.key : undefined;
  const followed = useRef<{ readonly key: string | undefined }>(undefined);
  useLayoutEffect(() => {
    if (!loaded) return;
    const first = followed.current === undefined;
    if (sent === undefined ? !first : followed.current?.key === sent) return;
    followed.current = { key: sent };
    const box = scroller.current;
    if (!first && box !== null) box.scrollTop = box.scrollHeight;
  }, [loaded, sent]);

  // The replies drawn here count as seen on this device (P20 (hc)): their Activity items lose the
  // "passed unseen" mark, and a read report passing them later sets none. Only rows on the page
  // count: looked for now and whenever rows are added to the scroller (the list is a lazy part that
  // may draw late or after a retry, and scrolling draws other rows), each reply noted once.
  useEffect(() => {
    const box = scroller.current;
    const replies = new Map<string, string>();
    for (const entry of thread.entries)
      if (entry.kind === 'message') replies.set(entry.message.seq.toString(), entry.message.id);
    if (box === null || replies.size === 0) return;
    const noted = new Set<string>();
    const look = (): void => {
      const drawn: string[] = [];
      for (const row of box.querySelectorAll<HTMLElement>('[data-seq]')) {
        const id = replies.get(row.dataset.seq ?? '');
        if (id !== undefined && !noted.has(id)) {
          noted.add(id);
          drawn.push(id);
        }
      }
      if (drawn.length > 0) client.noteRepliesSeen(drawn);
    };
    look();
    const observer = new MutationObserver(look);
    observer.observe(box, {
      childList: true,
      subtree: true,
      attributes: true,
      attributeFilter: ['data-seq'],
    });
    return () => {
      observer.disconnect();
    };
  }, [thread.entries, client]);

  const onKeyDown = (event: KeyboardEvent<HTMLElement>): void => {
    if (event.key !== 'Escape' || event.defaultPrevented) return;
    const target = event.target;
    if (target instanceof HTMLTextAreaElement || target instanceof HTMLInputElement) return;
    event.preventDefault();
    onClose();
  };

  let body: ReactNode;
  if (!thread.loaded || (thread.rootState === 'loading' && thread.entries.length === 0)) {
    body = (
      <div className="flex justify-center p-6" aria-busy>
        <Spinner label={t('loading')} />
      </div>
    );
  } else if (thread.rootState === 'missing' && thread.entries.length === 0) {
    body = <p className="p-4 text-sm text-fg-muted">{t('missing')}</p>;
  } else {
    body = (
      <>
        {thread.rootState === 'hidden' ? (
          <p className="px-4 pt-3 text-sm text-fg-muted italic">{t('hidden')}</p>
        ) : null}
        {thread.hasOlder ? (
          <div className="flex justify-center px-4 py-2">
            {thread.loading ? (
              <Spinner size="sm" label={t('olderLoading')} />
            ) : (
              <Button size="sm" variant="ghost" onClick={thread.loadOlder}>
                {t('olderReplies')}
              </Button>
            )}
          </div>
        ) : null}
        {renderList(
          entries,
          t('repliesLabel'),
          targetKey === undefined
            ? undefined
            : { key: targetKey, focus: true, request: targetRequest },
        )}
        {thread.entries.length === 0 && thread.rootState === 'shown' ? (
          <p className="px-4 py-2 text-sm text-fg-muted">{t('noReplies')}</p>
        ) : null}
      </>
    );
  }

  return (
    // Escape anywhere in the panel but the field closes it.
    // eslint-disable-next-line jsx-a11y/no-static-element-interactions -- a key shortcut, not a control
    <div className="flex h-full min-h-0 flex-col" onKeyDown={onKeyDown}>
      <header className="flex h-(--yk-size-control-lg) shrink-0 items-center gap-2 border-b border-line px-4">
        <div className="min-w-0 flex-1">
          <h2 ref={heading} tabIndex={-1} className="truncate text-md font-semibold outline-none">
            {t('panelTitle')}
          </h2>
          <p className="truncate text-xs text-fg-muted">{name}</p>
        </div>
        <IconButton label={t('close')} icon={<X aria-hidden />} size="sm" onClick={onClose} />
      </header>
      {!closed ? null : (
        <div className="p-2">
          <Banner tone="info">{t('unavailable')}</Banner>
        </div>
      )}
      {thread.failed ? (
        <div className="p-2">
          <Banner
            tone="warning"
            action={
              <Button size="sm" variant="secondary" onClick={thread.retry}>
                {t('retry')}
              </Button>
            }
          >
            {t('failed')}
          </Banner>
        </div>
      ) : null}
      <div ref={scroller} className="min-h-0 flex-1 overflow-y-auto py-2">
        <div ref={content}>{body}</div>
      </div>
      {composer}
    </div>
  );
}
