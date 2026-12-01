import { usePresence, usePresenceInterest, useUserName } from '../../data/index.ts';
import { Avatar, useT } from '../../ui/index.ts';
import { timelineMessages } from './messages.ts';
import { useConversationStatus } from './status.ts';

const NO_ONE: readonly string[] = [];

/** The open conversation's name above the timeline (a direct conversation: the other person). */
export function ConversationHeader({ conversationId }: { conversationId: string }) {
  const t = useT(timelineMessages);
  const status = useConversationStatus(conversationId);
  const view = status.kind === 'known' ? status.view : undefined;
  const peer = view?.type === 'dm' ? view.dmPeerId : undefined;
  const peerName = useUserName(peer);
  usePresenceInterest(peer === undefined ? NO_ONE : [peer]);
  const online = usePresence(peer ?? '');
  const title =
    view === undefined
      ? t(status.kind === 'unknown' ? 'conversationUnknownTitle' : 'conversationLoading')
      : peer !== undefined
        ? peerName
        : (view.title ?? t('conversationUntitled'));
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
