import {
  useConversationName,
  useConversationStatus,
  usePresence,
  usePresenceInterest,
} from '../../data/index.ts';
import { Avatar, useT } from '../../ui/index.ts';
import { timelineMessages } from './messages.ts';

const NO_ONE: readonly string[] = [];

/**
 * The open conversation's name above the timeline, by the list's rule (a direct conversation: the
 * other person; a team's General channel: "General").
 */
export function ConversationHeader({ conversationId }: { conversationId: string }) {
  const t = useT(timelineMessages);
  const status = useConversationStatus(conversationId);
  const view = status.kind === 'known' ? status.view : undefined;
  const peer = view?.type === 'dm' ? view.dmPeerId : undefined;
  const name = useConversationName(view);
  usePresenceInterest(peer === undefined ? NO_ONE : [peer]);
  const online = usePresence(peer ?? '');
  const title =
    view === undefined
      ? t(status.kind === 'unknown' ? 'conversationUnknownTitle' : 'conversationLoading')
      : name;
  return (
    <header className="flex h-(--yk-size-control-lg) shrink-0 items-center gap-3 border-b border-line bg-surface px-4">
      <Avatar
        name={title}
        size="sm"
        {...(peer === undefined || online === undefined
          ? {}
          : { presence: online ? 'online' : 'offline' })}
      />
      <h2 className="truncate text-md font-semibold">{title}</h2>
    </header>
  );
}
