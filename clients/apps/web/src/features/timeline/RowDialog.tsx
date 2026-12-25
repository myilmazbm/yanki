import type { MessageView } from '@yanki/core';
import { Suspense, useEffect, useState } from 'react';
import type { ComponentType, ReactNode } from 'react';
import { useChatClient, useConversation } from '../../data/index.ts';
import { PartBoundary } from '../../shell/PartBoundary.tsx';
import { showAbove } from './kept.tsx';
import type { ReactionDetailProps } from './slots.ts';

export interface DialogState {
  readonly open: boolean;
  readonly onOpenChange: (open: boolean) => void;
}

/** Tells one opening from the next: each starts with a state of its own. */
let openings = 0;

/**
 * Opens a dialog of a message above the rows (`kept.tsx`): it stays, whatever the list behind it
 * does, until the person closes it or leaves the conversation. Closed, it stays mounted until
 * another part takes its place: a dialog whose code could not be loaded closes and leaves the note.
 */
export function openRowDialog({
  conversationId,
  from,
  onOpenChange,
  draw,
}: {
  readonly conversationId: string;
  /** An element of the row it is opened from: its list takes the focus when the row is gone. */
  readonly from: Element | null;
  readonly onOpenChange: (open: boolean) => void;
  readonly draw: (state: DialogState) => ReactNode;
}): void {
  openings += 1;
  const key = openings;
  const feed = from?.closest('[role="feed"]') ?? null;
  const show = (open: boolean): void => {
    onOpenChange(open);
    showAbove(
      conversationId,
      <RowDialog key={key} open={open} feed={feed} onFailed={close}>
        {draw({ open, onOpenChange: show })}
      </RowDialog>,
    );
  };
  const close = (): void => {
    show(false);
  };
  show(true);
}

function RowDialog({
  open,
  feed,
  onFailed,
  children,
}: {
  readonly open: boolean;
  readonly feed: Element | null;
  readonly onFailed: () => void;
  readonly children: ReactNode;
}) {
  // The dialog gives the focus back to the menu's button. When that went with its row the focus
  // would fall to the page: it goes to the list's active message.
  useEffect(() => {
    if (open) return undefined;
    const timer = setTimeout(() => {
      if (document.activeElement !== document.body) return;
      const list = feed?.isConnected === true ? feed : document.querySelector('[role="feed"]');
      const back = list?.querySelector('[data-active]') ?? list;
      if (back instanceof HTMLElement) back.focus();
    }, 0);
    return () => {
      clearTimeout(timer);
    };
  }, [open, feed]);
  return (
    // Only a failed load draws something here: the dialogs draw on the page's body.
    <div className="fixed inset-x-0 bottom-32 z-(--yk-z-dialog) mx-auto w-max max-w-80 rounded-md border border-line bg-raised px-2 py-1 shadow-popover empty:hidden">
      <PartBoundary onFailed={onFailed}>
        <Suspense fallback={null}>{children}</Suspense>
      </PartBoundary>
    </div>
  );
}

/** "Who reacted" with the message as the store holds it, which its row no longer passes on. */
export function LiveReactionDetail({
  Detail,
  view,
  open,
  onOpenChange,
}: DialogState & {
  readonly Detail: ComponentType<ReactionDetailProps>;
  readonly view: MessageView;
}) {
  const client = useChatClient();
  const { conversationId, clientMsgId, id } = view;
  const version = useConversation(conversationId)?.messagesVersion;
  const [live, setLive] = useState(view);
  useEffect(() => {
    if (!open) return undefined;
    let current = true;
    const ref = id === undefined ? { clientMsgId } : { messageId: id };
    client.messageView(conversationId, ref).then(
      (found) => {
        // No reaction left (or no message): the names already read stay, there are none to read.
        if (current && found !== undefined && found.displayReactions.length > 0) setLive(found);
      },
      () => undefined,
    );
    return () => {
      current = false;
    };
  }, [client, conversationId, clientMsgId, id, open, version]);
  return (
    <Detail conversationId={conversationId} view={live} open={open} onOpenChange={onOpenChange} />
  );
}
