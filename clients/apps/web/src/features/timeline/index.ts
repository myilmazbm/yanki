// The timeline of a conversation (m3-web-chat): what the shell puts in the middle pane.
//
// Jumping to a message (P19 (f)) has one entry point: the conversation route with a `seq`
// search parameter, `/c/$conversationId?seq=<seq>`; the route passes it to `ConversationTimeline`
// as `targetSeq` and drops it again through `onLeaveTarget`.
export { ConversationHeader } from './ConversationHeader.tsx';
export { ConversationTimeline } from './Timeline.tsx';
export type { ConversationTimelineProps } from './Timeline.tsx';
export { TypingIndicator } from './TypingIndicator.tsx';
export { parseSeq } from './target.ts';
