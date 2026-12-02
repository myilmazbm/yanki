import type { MessageView } from '@yanki/core';
import { Suspense } from 'react';
import { PartBoundary } from '../../shell/PartBoundary.tsx';
import { reactionDetailDialogPart } from './parts.ts';

/**
 * The dialog and its paged read load when first opened, or on idle (out of the first load); when
 * they cannot be loaded the boundary's note stands under the message instead.
 */
const ReactionDetailDialog = reactionDetailDialogPart.Component;

/**
 * Who reacted with which emoji, from a message's menu (see `ReactionDetailDialog`). The caller
 * mounts it when first opened and keeps it, so closing returns the focus where it came from.
 */
export function ReactionDetail(props: {
  readonly conversationId: string;
  readonly view: MessageView;
  readonly open: boolean;
  readonly onOpenChange: (open: boolean) => void;
}) {
  // A failed load closes the dialog: the retry then loads the code without opening it by itself.
  return (
    <PartBoundary
      className="mt-1 px-2"
      onFailed={() => {
        props.onOpenChange(false);
      }}
    >
      <Suspense fallback={null}>
        <ReactionDetailDialog {...props} />
      </Suspense>
    </PartBoundary>
  );
}
