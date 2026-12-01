import { Composer } from '../features/composer/index.ts';
import {
  ConversationHeader,
  ConversationTimeline,
  TypingIndicator,
} from '../features/timeline/index.ts';

/**
 * The open conversation in the Chat section's main pane, beside the conversation list (K3): the
 * header, the timeline, who is typing and the writing field. The shell joins the features here;
 * they do not import each other. Tab order: the list, the timeline (one tab stop, the arrow keys
 * move between messages), the writing field.
 */
export function ConversationScreen({
  conversationId,
  targetSeq,
  onLeaveTarget,
}: {
  readonly conversationId: string;
  readonly targetSeq: bigint | undefined;
  readonly onLeaveTarget: () => void;
}) {
  return (
    <div className="flex h-full min-h-0 flex-col">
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
  );
}
