import { Suspense, useEffect, useMemo, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { CallSlot } from '../features/calls/slots.tsx';
import { Composer } from '../features/composer/index.ts';
import { FileDropZone } from '../files/index.ts';
import { ReactionBar, ReactionDetail } from '../features/reactions/index.ts';
import { ThreadSummary } from '../features/threads/index.ts';
import {
  ConversationHeader,
  ConversationTimeline,
  MessageSlotsContext,
  onJumpAgain,
  OperationFailureAnnouncer,
  TypingIndicator,
} from '../features/timeline/index.ts';
import type { CallBackProps, MessageSlots } from '../features/timeline/index.ts';
import {
  useConnectionState,
  useConversation,
  useFeatureLevel,
  useOutdated,
} from '../data/index.ts';
import type { TimelineEntry } from '../data/index.ts';
import { Spinner, useT } from '../ui/index.ts';
import {
  messageEditorPart,
  messageListPart,
  preloadConversationParts,
  reactButtonPart,
  threadPanelPart,
} from './conversationParts.ts';
import { shellMessages } from './messages.ts';
import { PartBoundary } from './PartBoundary.tsx';

/**
 * The thread panel and its message list load when a thread is first opened; a row's "add a
 * reaction" with its actions and its editor when first used; all of them on idle once a
 * conversation is open (`conversationParts.ts`). Each is drawn inside a boundary of its own.
 */
const ThreadPanel = threadPanelPart.Component;
const ReactButton = reactButtonPart.Component;
const MessageList = messageListPart.Component;
const MessageEditor = messageEditorPart.Component;

/** "Call back" on a call card: drawn by the calls once their chunk is there (M5). */
function CallBack(props: CallBackProps) {
  return <CallSlot name="call-back" {...props} />;
}

/** The parts of a row inside the thread panel: no thread summary and no "reply in thread". */
const THREAD_SLOTS: MessageSlots = {
  Reactions: ReactionBar,
  ReactButton,
  ReactionDetail,
  Editor: MessageEditor,
  CallBack,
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
  const online = useConnectionState() === 'online';
  // A drop anywhere in the conversation (or in the thread panel, for the thread) is one message.
  const view = useConversation(conversationId);
  const outdated = useOutdated();
  const drops = useFeatureLevel() >= 4 && !outdated && view !== undefined && view.archived !== true;
  // Every action that opens a thread, also the one already open, takes the focus to the panel's
  // heading (P20 (gk)): a count the panel follows.
  const [threadFocus, setThreadFocus] = useState(0);
  // A thread opened from this screen (a root's summary) is not a jump's: a `seq` still in the
  // address belongs to the main timeline then. A new `seq` (a link) is a jump's again.
  const [openedHere, setOpenedHere] = useState<string>();
  const [seenTarget, setSeenTarget] = useState(targetSeq);
  // Counts the jumps, for the panel: a reply's link followed again shows the reply again.
  const [jumps, setJumps] = useState(0);
  if (targetSeq !== seenTarget) {
    setSeenTarget(targetSeq);
    if (targetSeq !== undefined) {
      setOpenedHere(undefined);
      setJumps((count) => count + 1);
    }
    // A link that names the thread already open (Activity, Search, a message link while this
    // screen stays) opens it again: the focus goes to the panel, as from the timeline (P20 (gk)).
    if (targetSeq !== undefined && threadId !== undefined) setThreadFocus((count) => count + 1);
  }
  // The link to the address already shown: nothing changes there, so the timeline and this hear it.
  useEffect(
    () =>
      onJumpAgain((id) => {
        if (id !== conversationId) return;
        setOpenedHere(undefined);
        setJumps((count) => count + 1);
      }),
    [conversationId],
  );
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
        setThreadFocus((count) => count + 1);
        setOpenedHere(rootId);
        open.current(rootId);
      },
    }),
    [],
  );
  // The parts behind the actions load on idle once the conversation is drawn and the connection
  // is open (once per page), so an action taken after the network is cut does not need them.
  useEffect(() => {
    if (online) preloadConversationParts();
  }, [online]);
  return (
    <MessageSlotsContext value={slots}>
      <OperationFailureAnnouncer />
      <div className="flex h-full min-h-0">
        <FileDropZone
          target={{ conversationId }}
          enabled={drops}
          className="flex min-w-0 flex-1 flex-col"
        >
          <ConversationHeader
            conversationId={conversationId}
            actions={<CallSlot name="conversation-header" conversationId={conversationId} />}
          />
          {/* The calls' "live, join" band (M5): directly before the timeline, which it keeps still. */}
          <CallSlot name="conversation-banner" conversationId={conversationId} />
          <div className="min-h-0 flex-1">
            <ConversationTimeline
              conversationId={conversationId}
              targetSeq={targetSeq}
              onLeaveTarget={onLeaveTarget}
              // A target in an open thread is a reply: the panel's row takes the focus (P20 (gb)).
              focusTarget={threadId === undefined}
            />
          </div>
          <TypingIndicator conversationId={conversationId} />
          <Composer conversationId={conversationId} />
        </FileDropZone>
        {threadId === undefined ? null : (
          <aside
            aria-label={t('threadPane')}
            className="flex w-(--yk-layout-panel) shrink-0 flex-col border-s border-line bg-surface"
          >
            <FileDropZone
              target={{ conversationId, parentId: threadId }}
              enabled={drops}
              className="flex min-h-0 flex-1 flex-col"
            >
              {/* The panel's own close control and Escape come with its code: the note offers one. */}
              <PartBoundary className="p-4" onDismiss={onCloseThread}>
                <Suspense fallback={<ThreadLoading label={t('threadLoading')} />}>
                  <MessageSlotsContext value={THREAD_SLOTS}>
                    <ThreadPanel
                      key={`${conversationId}:${threadId}`}
                      conversationId={conversationId}
                      rootId={threadId}
                      focusRequest={threadFocus}
                      targetSeq={openedHere === threadId ? undefined : targetSeq}
                      targetRequest={jumps}
                      onClose={onCloseThread}
                      renderList={renderList}
                      composer={<Composer conversationId={conversationId} parentId={threadId} />}
                    />
                  </MessageSlotsContext>
                </Suspense>
              </PartBoundary>
            </FileDropZone>
          </aside>
        )}
      </div>
    </MessageSlotsContext>
  );
}

function ThreadLoading({ label }: { readonly label: string }) {
  return (
    <div className="flex justify-center p-6">
      <Spinner label={label} />
    </div>
  );
}

/**
 * The panel's list is a lazy part of its own: while it loads (or after it failed) the panel stays
 * with its heading, which holds the focus (P20 (gk)); it does not hide the panel.
 */
function renderList(
  entries: readonly TimelineEntry[],
  label: string,
  target: { readonly key: string; readonly focus: boolean; readonly request: number } | undefined,
): ReactNode {
  return (
    <PartBoundary className="px-4 py-2">
      <Suspense fallback={<ThreadListLoading />}>
        <MessageList entries={entries} label={label} target={target} />
      </Suspense>
    </PartBoundary>
  );
}

function ThreadListLoading() {
  const t = useT(shellMessages);
  return <ThreadLoading label={t('threadLoading')} />;
}
