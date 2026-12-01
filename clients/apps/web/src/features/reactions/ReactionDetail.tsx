import type { MessageView } from '@yanki/core';
import { lazy, Suspense } from 'react';

/** The dialog and its paged read load when first opened (out of the first load). */
const ReactionDetailDialog = lazy(() => import('./ReactionDetailDialog.tsx'));

/** Who reacted with which emoji, from a message's menu (see `ReactionDetailDialog`). */
export function ReactionDetail(props: {
  readonly conversationId: string;
  readonly view: MessageView;
  readonly open: boolean;
  readonly onOpenChange: (open: boolean) => void;
}) {
  if (!props.open) return null;
  return (
    <Suspense fallback={null}>
      <ReactionDetailDialog {...props} />
    </Suspense>
  );
}
