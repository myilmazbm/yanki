// The timeline of a conversation: what the shell puts in the Chat section's main pane
// (`shell/ConversationScreen.tsx`).
//
// Jumping to a message (P19 (f)) has one entry point: the conversation route of the Chat section
// with a `seq` search parameter, `/chat/<conversationId>?seq=<seq>` (`shell/conversationRoute.ts`);
// the route validates it with `parseSeq`, passes it to `ConversationTimeline` as `targetSeq` and
// drops it again through `onLeaveTarget`.
export { ConversationHeader } from './ConversationHeader.tsx';
export { ConversationTimeline } from './Timeline.tsx';
export type { ConversationTimelineProps } from './Timeline.tsx';
export { TypingIndicator } from './TypingIndicator.tsx';
export { onJumpAgain, parseSeq } from './target.ts';
// M3 (m3-web-features): the parts other features draw in a row (the shell fills them) and the
// announcement of refused changes. The list the thread panel draws its messages with
// (`MessageList.tsx`) loads with the panel: not exported here, so it stays out of the first load.
export { OperationFailureAnnouncer } from './FailureAnnouncer.tsx';
/** The idle preload of a row's actions, its dialog and the failure note (`shell/conversationParts.ts`). */
export { preloadTimelineParts } from './parts.ts';
export { MessageSlotsContext } from './slots.ts';
export type {
  CallBackProps,
  EditorProps,
  MessageSlots,
  ReactButtonProps,
  ReactionDetailProps,
  ReactionsPartProps,
  RowPartProps,
  ThreadSummaryProps,
} from './slots.ts';
