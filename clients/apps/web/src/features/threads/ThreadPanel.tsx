import { X } from 'lucide-react';
import { useEffect, useMemo, useRef, useState } from 'react';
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
  readonly onClose: () => void;
  /**
   * Draws the root and the replies (the shell gives the timeline's message list); `target` is the
   * row a jump asked for.
   */
  readonly renderList: (
    entries: readonly TimelineEntry[],
    label: string,
    target: { readonly key: string; readonly focus: boolean } | undefined,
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
 * survives a reload. Escape (outside the field and the menus) closes it.
 */
export default function ThreadPanel({
  conversationId,
  rootId,
  focusRequest = 0,
  targetSeq,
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
          targetKey === undefined ? undefined : { key: targetKey, focus: true },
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
        {body}
      </div>
      {composer}
    </div>
  );
}
