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
export { parseSeq } from './target.ts';
