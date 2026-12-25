import type { ChatState, MessageView } from '@yanki/core';
import { MessageSquareText } from 'lucide-react';
import { memo, useCallback } from 'react';
import { useChatSelector } from '../../data/index.ts';
import { useDayStart } from '../../platform/day.ts';
import { useFormatters, useT } from '../../ui/index.ts';
import { threadMessages } from './messages.ts';

/** What the root's button adds for a reply passed unseen, by the Activity item's kind. */
const UNSEEN = {
  mention: 'unseenMention',
  everyone: 'unseenEveryone',
  threadReply: 'unseenReply',
} as const;

/**
 * A root's thread summary under it ("Thread (T1)"): how many replies and when the last came, as
 * the button that opens the thread in the side pane. The count is the engine's derived summary;
 * when it is stale (replies the device may not have) the panel reads the thread's page on opening.
 * While a reply of the thread carries the Activity item's "passed unseen" mark (P20 (hc): this
 * device read past it before the thread panel drew it) the button says what is waiting there; it
 * reads that from the store's small set of roots, not from the message view.
 */
export const ThreadSummary = memo(function ThreadSummary({
  view,
  tabIndex,
  onOpen,
}: {
  readonly conversationId: string;
  readonly view: MessageView;
  readonly tabIndex: number;
  readonly onOpen: () => void;
}) {
  const t = useT(threadMessages);
  const format = useFormatters();
  const id = view.id;
  const unseen = useChatSelector(
    useCallback(
      (state: ChatState) => (id === undefined ? undefined : state.unseenThreads?.get(id)),
      [id],
    ),
  );
  const today = useDayStart();
  const thread = view.thread;
  if (thread === undefined || thread.replyCount === 0) return null;
  const last = thread.lastReplyAt;
  return (
    <button
      type="button"
      tabIndex={tabIndex}
      onClick={onOpen}
      className="mt-1 inline-flex items-center gap-1.5 rounded-md px-1 text-sm font-semibold text-accent-fg hover:underline [&_svg]:size-(--yk-size-icon-sm)"
    >
      <MessageSquareText aria-hidden />
      <span>{t('replies', { count: thread.replyCount })}</span>
      {unseen === undefined ? null : (
        <span className="rounded-sm border border-accent px-1 text-xs">{t(UNSEEN[unseen])}</span>
      )}
      {last === undefined ? null : (
        <span className="font-normal text-fg-muted">
          {/* The day separator above is the root's: a reply of another day names its own. */}
          {t('lastReply', { time: last < today ? format.dateTime(last) : format.time(last) })}
        </span>
      )}
    </button>
  );
});
