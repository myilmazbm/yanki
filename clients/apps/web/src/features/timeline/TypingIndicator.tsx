import { useTyping, useUserName } from '../../data/index.ts';
import { useT } from '../../ui/index.ts';
import { timelineMessages } from './messages.ts';

/**
 * Who is typing in the open conversation, under the timeline. It reads the typing state alone, so
 * an indicator coming and going never re-renders the timeline. It is not a live region: screen
 * readers are not interrupted by it.
 */
export function TypingIndicator({ conversationId }: { conversationId: string }) {
  const t = useT(timelineMessages);
  const typing = useTyping(conversationId);
  const first = useUserName(typing.at(0));
  const second = useUserName(typing.at(1));
  const text =
    typing.length === 0
      ? ''
      : typing.length === 1
        ? t('typingOne', { name: first })
        : typing.length === 2
          ? t('typingTwo', { first, second })
          : t('typingMany');
  // A constant height: the indicator appearing does not move the timeline above it.
  return <p className="h-(--yk-size-icon-md) truncate px-6 text-xs text-fg-muted italic">{text}</p>;
}
