import type { MessageView } from '@yanki/core';
import { MessageSquareText } from 'lucide-react';
import { memo } from 'react';
import { useFormatters, useT } from '../../ui/index.ts';
import { threadMessages } from './messages.ts';

/**
 * A root's thread summary under it ("Thread (T1)"): how many replies and when the last came, as
 * the button that opens the thread in the side pane. The count is the engine's derived summary;
 * when it is stale (replies the device may not have) the panel reads the thread's page on opening.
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
      {last === undefined ? null : (
        <span className="font-normal text-fg-muted">
          {t('lastReply', { time: format.time(last) })}
        </span>
      )}
    </button>
  );
});
