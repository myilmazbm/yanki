import { useT } from '../ui/index.ts';
import { Composer } from '../features/composer/index.ts';
import {
  ConversationHeader,
  ConversationTimeline,
  TypingIndicator,
} from '../features/timeline/index.ts';
import { shellMessages } from './messages.ts';
import { SectionLayout } from './SectionLayout.tsx';

/**
 * The Chat section with a conversation open: the list (m3-web-nav's, a placeholder until it is
 * merged), and in the middle pane the header, the timeline, who is typing and the writing field
 * (m3-web-chat). The shell collects the features; they do not import each other.
 */
export function ConversationScreen({
  conversationId,
  targetSeq,
  onLeaveTarget,
}: {
  conversationId: string;
  targetSeq: bigint | undefined;
  onLeaveTarget: () => void;
}) {
  const t = useT(shellMessages);
  return (
    <SectionLayout
      listLabel={t('navChat')}
      list={<p className="p-4 text-sm text-fg-muted">{t('chatListPlaceholder')}</p>}
      main={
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
      }
    />
  );
}
