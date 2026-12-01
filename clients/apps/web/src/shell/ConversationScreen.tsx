import { lazy, Suspense, useEffect, useMemo, useRef } from 'react';
import type { ReactNode } from 'react';
import { Composer } from '../features/composer/index.ts';
import { ReactionBar, ReactionDetail } from '../features/reactions/index.ts';
import { ThreadSummary } from '../features/threads/index.ts';
import {
  ConversationHeader,
  ConversationTimeline,
  MessageSlotsContext,
  OperationFailureAnnouncer,
  TypingIndicator,
} from '../features/timeline/index.ts';
import type { MessageSlots } from '../features/timeline/index.ts';
import type { TimelineEntry } from '../data/index.ts';
import { Spinner, useT } from '../ui/index.ts';
import { shellMessages } from './messages.ts';

/** The thread panel loads when a thread is first opened (out of the first load). */
const ThreadPanel = lazy(() => import('../features/threads/ThreadPanel.tsx'));
/** A row's "add a reaction" and its editor load with its actions, when first used. */
const ReactButton = lazy(() =>
  import('../features/reactions/ReactButton.tsx').then((module) => ({
    default: module.ReactButton,
  })),
);
/** The thread panel's message list loads with it. */
const MessageList = lazy(() =>
  import('../features/timeline/MessageList.tsx').then((module) => ({
    default: module.MessageList,
  })),
);
const MessageEditor = lazy(() =>
  import('../features/composer/MessageEditor.tsx').then((module) => ({
    default: module.MessageEditor,
  })),
);

/** The parts of a row inside the thread panel: no thread summary and no "reply in thread". */
const THREAD_SLOTS: MessageSlots = {
  Reactions: ReactionBar,
  ReactButton,
  ReactionDetail,
  Editor: MessageEditor,
};

/**
 * The open conversation in the Chat section's main pane, beside the conversation list (K3): the
 * header, the timeline, who is typing and the writing field, and the thread panel in the side pane
 * while a thread is open. The shell joins the features here; they do not import each other: the
 * reactions, the thread summary and the editor reach the timeline's rows through
 * `MessageSlotsContext`, the thread panel draws its messages with the timeline's list and writes
 * with the composer. Tab order: the list, the timeline (one tab stop, the arrow keys move between
 * messages), the writing field, then the thread panel.
 */
export function ConversationScreen({
  conversationId,
  targetSeq,
  threadId,
  onLeaveTarget,
  onOpenThread,
  onCloseThread,
}: {
  readonly conversationId: string;
  readonly targetSeq: bigint | undefined;
  readonly threadId: string | undefined;
  readonly onLeaveTarget: () => void;
  readonly onOpenThread: (rootId: string) => void;
  readonly onCloseThread: () => void;
}) {
  const t = useT(shellMessages);
  // The rows read the slots: one value per screen, the route's latest callback behind it.
  const open = useRef(onOpenThread);
  useEffect(() => {
    open.current = onOpenThread;
  });
  const slots = useMemo<MessageSlots>(
    () => ({
      ...THREAD_SLOTS,
      ThreadSummary,
      openThread: (rootId: string) => {
        open.current(rootId);
      },
    }),
    [],
  );
  return (
    <MessageSlotsContext value={slots}>
      <OperationFailureAnnouncer />
      <div className="flex h-full min-h-0">
        <div className="flex min-w-0 flex-1 flex-col">
          <ConversationHeader conversationId={conversationId} />
          <div className="min-h-0 flex-1">
            <ConversationTimeline
              conversationId={conversationId}
              targetSeq={targetSeq}
              onLeaveTarget={onLeaveTarget}
            />
          </div>
          <TypingIndicator conversationId={conversationId} />
          <Composer conversationId={conversationId} />
        </div>
        {threadId === undefined ? null : (
          <aside
            aria-label={t('threadPane')}
            className="flex w-(--yk-layout-panel) shrink-0 flex-col border-s border-line bg-surface"
          >
            <Suspense
              fallback={
                <div className="flex justify-center p-6">
                  <Spinner label={t('threadLoading')} />
                </div>
              }
            >
              <MessageSlotsContext value={THREAD_SLOTS}>
                <ThreadPanel
                  key={`${conversationId}:${threadId}`}
                  conversationId={conversationId}
                  rootId={threadId}
                  onClose={onCloseThread}
                  renderList={renderList}
                  composer={<Composer conversationId={conversationId} parentId={threadId} />}
                />
              </MessageSlotsContext>
            </Suspense>
          </aside>
        )}
      </div>
    </MessageSlotsContext>
  );
}

function renderList(entries: readonly TimelineEntry[], label: string): ReactNode {
  return <MessageList entries={entries} label={label} />;
}
