import {
  ConversationTitleText,
  useConversationStatus,
  useConversationTitle,
  usePresence,
  usePresenceInterest,
  useTeamName,
} from '../../data/index.ts';
import { Users } from 'lucide-react';
import type { ReactNode } from 'react';
import { useOpenChannelDetails } from '../../shell/channelDetails.ts';
import { useGroupDetails } from '../../shell/groupDetails.tsx';
import { Avatar, IconButton, useT } from '../../ui/index.ts';
import { timelineMessages } from './messages.ts';

const NO_ONE: readonly string[] = [];

/**
 * The open conversation's name above the timeline, by the list's rule (a direct conversation: the
 * other person; a team's General channel: "General"; a channel with its team's name after its own,
 * P20 (fz): on both of its routes, as this is the last place a wrong channel can be noticed).
 */
export function ConversationHeader({
  conversationId,
  actions,
}: {
  conversationId: string;
  /** Drawn before the details: the calls' buttons (the shell places their slot, M5). */
  actions?: ReactNode;
}) {
  const t = useT(timelineMessages);
  const status = useConversationStatus(conversationId);
  const view = status.kind === 'known' ? status.view : undefined;
  const peer = view?.type === 'dm' ? view.dmPeerId : undefined;
  const name = useConversationTitle(view);
  const openDetails = useGroupDetails();
  const openChannelDetails = useOpenChannelDetails();
  // A channel's details live on its team's page: offered once the team is known.
  const teamId = view?.type === 'channel' ? view.teamId : undefined;
  const teamKnown = useTeamName(teamId) !== undefined;
  usePresenceInterest(peer === undefined ? NO_ONE : [peer]);
  const online = usePresence(peer ?? '');
  const title =
    view === undefined
      ? t(status.kind === 'unknown' ? 'conversationUnknownTitle' : 'conversationLoading')
      : name.name;
  return (
    <header className="flex h-(--yk-size-control-lg) shrink-0 items-center gap-3 border-b border-line bg-surface px-4">
      <Avatar
        name={title}
        size="sm"
        {...(peer === undefined || online === undefined
          ? {}
          : { presence: online ? 'online' : 'offline' })}
      />
      <h2 className="min-w-0 flex-1 truncate text-md font-semibold">
        {view === undefined ? title : <ConversationTitleText title={name} />}
      </h2>
      {actions}
      {view?.type === 'group' && openDetails !== null ? (
        // A group's details (P20 (ge)): its members, adding people, leaving.
        <IconButton
          label={t('groupDetails')}
          icon={<Users aria-hidden />}
          size="sm"
          onClick={() => {
            openDetails(conversationId);
          }}
        />
      ) : null}
      {teamId !== undefined && teamKnown ? (
        // A channel's details (P20 (hc) 3): the team page's dialog; closing it comes back here.
        <IconButton
          label={t('channelDetails')}
          icon={<Users aria-hidden />}
          size="sm"
          // The team page puts the focus back here when the details close onto this conversation.
          data-channel-details={conversationId}
          onClick={() => {
            openChannelDetails(teamId, conversationId);
          }}
        />
      ) : null}
    </header>
  );
}
