import { Link, useNavigate, useParams, useRouter, useSearch } from '@tanstack/react-router';
import type { Channel, ChatState, Team, TeamView } from '@yanki/core';
import { normalizeId, useChatSelector } from '@yanki/hooks';
import { Archive, Lock, LogOut, Pencil, Plus, Settings2 } from 'lucide-react';
import { useEffect, useState } from 'react';
import {
  useChatClient,
  useConnectionState,
  useConversation,
  useSelfId,
  useUserName,
} from '../../data/index.ts';
import { usePaged } from '../../data/paged.ts';
import { announce, Banner, Button, cx, Spinner, useT } from '../../ui/index.ts';
import { ChannelDialog } from './ChannelDialog.tsx';
import { onChannelDetailsEntry, stepBackFromChannelDetails } from './detailsHistory.ts';
import { ConfirmDialog, CreateChannelDialog, EditTeamDialog } from './dialogs.tsx';
import { TeamMembers } from './MembersPanel.tsx';
import { teamsMessages } from './messages.ts';
import { loadProblemText, problemText } from './problems.ts';
import { canJoinChannel, canManageTeam } from './rules.ts';
import type { TeamTab } from './routes.ts';

/** P5: the channel browser re-reads the list once a minute while it is open. */
export const CHANNEL_REFRESH_MS = 60_000;
/** The server's channel page (`limit` 1–200). */
const CHANNEL_PAGE = 100;

const teamsOf = (state: ChatState): readonly TeamView[] => state.teams;

/** `/teams/$teamId`: one team's page: its channels (the browser) and its members. */
export function TeamPage() {
  const t = useT(teamsMessages);
  const { teamId } = useParams({ from: '/_app/teams/$teamId' });
  const client = useChatClient();
  const teams = useChatSelector(teamsOf);
  const team = teams.find((view) => view.team.id === normalizeId(teamId))?.team;
  // A team the tree does not hold yet (a link, a team just joined): read the teams once before
  // saying it is not found.
  const [checked, setChecked] = useState<string | null>(null);
  const missing = team === undefined;
  useEffect(() => {
    if (!missing) return undefined;
    let live = true;
    client
      .refreshTeams()
      .catch(() => undefined)
      .finally(() => {
        if (live) setChecked(teamId);
      });
    return () => {
      live = false;
    };
  }, [client, missing, teamId]);
  if (team === undefined) {
    if (checked !== teamId) return <Spinner size="sm" label={t('loading')} className="m-6" />;
    return (
      <div className="flex flex-col gap-3 p-6">
        <Banner tone="info">{t('teamNotFound')}</Banner>
        <Link to="/teams" className="text-accent-fg underline">
          {t('backToTeams')}
        </Link>
      </div>
    );
  }
  return <TeamScreen key={team.id} team={team} />;
}

function TeamScreen({ team }: { readonly team: Team }) {
  const t = useT(teamsMessages);
  const client = useChatClient();
  const navigate = useNavigate();
  const search = useSearch({ from: '/_app/teams/$teamId' });
  const tab: TeamTab = search.tab ?? 'channels';
  const owner = canManageTeam(team.role);
  const [editing, setEditing] = useState(false);
  const [leaving, setLeaving] = useState(false);
  const [leaveText, setLeaveText] = useState('');
  const router = useRouter();
  // Details opened from a conversation's header: when they go (closed, or the browser's Back), the
  // header's button the dialog came from was unmounted with it, so the dialog's own focus return
  // finds nothing and leaves the focus on the body. The conversation's header button takes it,
  // two tasks later: after the dialog's own return, which Radix defers by one task.
  const returnTo =
    search.back === undefined || search.channel === undefined
      ? undefined
      : normalizeId(search.channel);
  useEffect(() => {
    if (returnTo === undefined) return;
    return () => {
      setTimeout(() => {
        setTimeout(() => {
          document.querySelector<HTMLElement>(`[data-channel-details="${returnTo}"]`)?.focus();
        });
      });
    };
  }, [returnTo]);

  async function prepareLeave() {
    setLeaveText(owner ? await lastOwnerText() : t('leaveTeamBody', { name: team.name }));
    setLeaving(true);
  }

  /**
   * The team's last owner is told what happens before leaving (protocol "Sahiplik devri"):
   * ownership passes to the member who joined first; a team without members stays without an
   * owner until an administrator assigns one. The member list is read for another owner (a few
   * pages at most); when it cannot tell, the text says "if".
   */
  async function lastOwnerText(): Promise<string> {
    const self = client.store.getState().userId;
    try {
      let cursor: string | undefined;
      for (let page = 0; page < 5; page++) {
        const read = await client.teamsApi.members(
          team.id,
          cursor === undefined ? { limit: 1000 } : { limit: 1000, cursor },
        );
        if (read.items.some((member) => member.role === 'owner' && member.userId !== self))
          return t('leaveTeamBody', { name: team.name });
        cursor = read.nextCursor;
        if (cursor === undefined) return t('leaveTeamLastOwner', { name: team.name });
      }
    } catch {
      // The plain conditional text below says what happens either way.
    }
    return t('leaveTeamMaybeLastOwner', { name: team.name });
  }

  return (
    <div className="flex h-full min-h-0 flex-col">
      <header className="flex shrink-0 flex-col gap-2 border-b border-line bg-surface px-6 py-4">
        <div className="flex flex-wrap items-center gap-2">
          <h1 className="min-w-0 flex-1 truncate text-xl font-semibold">{team.name}</h1>
          <span className="rounded-full border border-line px-2 text-sm text-fg-muted">
            {t(team.role === 'owner' ? 'roleOwner' : 'roleMember')}
          </span>
          {owner ? (
            <Button
              size="sm"
              onClick={() => {
                setEditing(true);
              }}
            >
              <Pencil aria-hidden className="size-(--yk-size-icon-sm)" />
              {t('editTeam')}
            </Button>
          ) : null}
          <Button
            size="sm"
            onClick={() => {
              void prepareLeave();
            }}
          >
            <LogOut aria-hidden className="size-(--yk-size-icon-sm)" />
            {t('leaveTeam')}
          </Button>
        </div>
        {team.description === undefined ? null : (
          <p className="text-md whitespace-pre-wrap text-fg-muted">{team.description}</p>
        )}
        <nav aria-label={t('teamViews')} className="flex gap-1">
          {(['channels', 'members'] as const).map((value) => (
            <Link
              key={value}
              to="/teams/$teamId"
              params={{ teamId: team.id }}
              search={value === 'channels' ? {} : { tab: value }}
              aria-current={tab === value ? 'page' : undefined}
              activeOptions={{ exact: true, includeSearch: true }}
              className={cx(
                'rounded-md px-3 py-1.5 text-md hover:bg-hover',
                tab === value ? 'selected-row font-semibold' : 'text-fg',
              )}
            >
              {t(value === 'channels' ? 'tabChannels' : 'tabMembers')}
            </Link>
          ))}
        </nav>
      </header>
      <div className="min-h-0 flex-1 overflow-y-auto p-6">
        {tab === 'channels' ? (
          <ChannelBrowser
            team={team}
            openChannelId={search.channel}
            onOpenSettings={(channelId) => {
              void navigate({
                to: '/teams/$teamId',
                params: { teamId: team.id },
                search: { channel: channelId },
              });
            }}
            onCloseSettings={(stay) => {
              const { channel, back } = search;
              // Opened from the channel's open conversation (its header): back there, unless the
              // user is no longer in the channel (left it here or elsewhere). A step back on the
              // entry the header pushed, so the dialog's close and the browser's Back end on the
              // same entry; opened directly on this address, the conversation replaces it.
              const channelId = channel === undefined ? '' : normalizeId(channel);
              const pushed = onChannelDetailsEntry(router, channelId);
              const toTeam = () => {
                void navigate({ to: '/teams/$teamId', params: { teamId: team.id }, replace: true });
              };
              if (
                back !== undefined &&
                !stay &&
                client.store.conversation(channelId) !== undefined
              ) {
                if (pushed) stepBackFromChannelDetails(router);
                else
                  void navigate({
                    to:
                      back === 'teams' ? '/teams/channel/$conversationId' : '/chat/$conversationId',
                    params: { conversationId: channelId },
                    replace: true,
                  });
                return;
              }
              // The user is no longer in the channel: the team page takes the conversation's entry
              // too (P20 (hd)), so Back goes where it went from the conversation.
              if (pushed) stepBackFromChannelDetails(router, toTeam);
              else toTeam();
            }}
            onOpenChannel={
              search.back === undefined
                ? undefined
                : () => {
                    // "Open the channel" from details its conversation's header opened: that
                    // conversation, once in the history (P20 (hd)), never a second entry after
                    // the details.
                    const channelId = normalizeId(search.channel ?? '');
                    if (onChannelDetailsEntry(router, channelId))
                      stepBackFromChannelDetails(router);
                    else
                      void navigate({
                        to: '/teams/channel/$conversationId',
                        params: { conversationId: channelId },
                        replace: true,
                      });
                  }
            }
          />
        ) : (
          <TeamMembers team={team} />
        )}
      </div>
      {owner ? <EditTeamDialog team={team} open={editing} onOpenChange={setEditing} /> : null}
      <ConfirmDialog
        open={leaving}
        onOpenChange={setLeaving}
        title={t('leaveTeamTitle', { name: team.name })}
        description={leaveText}
        confirm={t('leaveTeam')}
        action="leaveTeam"
        onConfirm={async () => {
          const self = client.store.getState().userId;
          if (self === null) return;
          await client.teamsApi.removeMember(team.id, self);
          announce(t('leftTeam', { name: team.name }));
          await client.refreshTeams();
          await navigate({ to: '/teams' });
        }}
      />
    </div>
  );
}

/**
 * The team's channels as the server lists them (P5: read when the browser opens and once a minute
 * while it is open): every public channel, and the private ones the caller is in, or all of them
 * for the team owner (name, topic, owner, member count, archive state: never their content, P4).
 */
function ChannelBrowser({
  team,
  openChannelId,
  onOpenSettings,
  onCloseSettings,
  onOpenChannel,
}: {
  readonly team: Team;
  readonly openChannelId: string | undefined;
  readonly onOpenSettings: (channelId: string) => void;
  /** `stay`: onto the team page whatever opened the dialog (the user left, or no such channel). */
  readonly onCloseSettings: (stay: boolean) => void;
  /** The dialog's "open the channel", when the details were opened for its conversation. */
  readonly onOpenChannel: (() => void) | undefined;
}) {
  const t = useT(teamsMessages);
  const client = useChatClient();
  const online = useConnectionState() === 'online';
  const [creating, setCreating] = useState(false);
  const channels = usePaged<Channel>(
    `channels:${team.id}`,
    (page) => client.teamsApi.channels(team.id, page),
    CHANNEL_PAGE,
  );
  const { refresh, loadMore, hasMore, status, items } = channels;

  useEffect(() => {
    const timer = setInterval(refresh, CHANNEL_REFRESH_MS);
    return () => {
      clearInterval(timer);
    };
  }, [refresh]);

  // A channel's settings asked for by id (the tree's channel menu): read on until it is found.
  const wanted =
    openChannelId === undefined
      ? undefined
      : items.find((channel) => channel.id === normalizeId(openChannelId));
  useEffect(() => {
    if (openChannelId !== undefined && wanted === undefined && hasMore && status === 'ready')
      loadMore();
  }, [openChannelId, wanted, hasMore, status, loadMore]);

  return (
    <section aria-labelledby="team-channels" className="flex max-w-3xl flex-col gap-3">
      <div className="flex items-center gap-2">
        <h2 id="team-channels" className="min-w-0 flex-1 text-lg font-semibold">
          {t('tabChannels')}
        </h2>
        <Button
          size="sm"
          variant="primary"
          onClick={() => {
            setCreating(true);
          }}
        >
          <Plus aria-hidden className="size-(--yk-size-icon-sm)" />
          {t('createChannel')}
        </Button>
      </div>
      {status === 'loading' ? <Spinner size="sm" label={t('loading')} /> : null}
      {status === 'failed' ? (
        <Banner
          tone="danger"
          action={
            <Button size="sm" onClick={refresh}>
              {t('retry')}
            </Button>
          }
        >
          {loadProblemText(t, channels.error, online, 'channelsLoadOffline')}
        </Banner>
      ) : null}
      <ul aria-label={t('channelsOf', { name: team.name })} className="flex flex-col gap-1">
        {items.map((channel) => (
          <ChannelEntry
            key={channel.id}
            team={team}
            channel={channel}
            onSettings={() => {
              onOpenSettings(channel.id);
            }}
            onChanged={(next) => {
              channels.replace((item) => item.id === next.id, next);
            }}
          />
        ))}
      </ul>
      {hasMore ? (
        <Button size="sm" className="self-start" disabled={status === 'more'} onClick={loadMore}>
          {status === 'more' ? t('loading') : t('loadMore')}
        </Button>
      ) : null}
      {openChannelId !== undefined && wanted === undefined && !hasMore && status === 'ready' ? (
        <Banner
          tone="info"
          onDismiss={() => {
            onCloseSettings(true);
          }}
        >
          {t('channelNotFound')}
        </Banner>
      ) : null}
      {/* The list read so far is what the duplicate rule knows of the team (P20 (fz)). */}
      <CreateChannelDialog team={team} known={items} open={creating} onOpenChange={setCreating} />
      {wanted === undefined ? null : (
        <ChannelDialog
          team={team}
          channel={wanted}
          known={items}
          open
          onOpenChange={(open) => {
            if (!open) onCloseSettings(false);
          }}
          onChanged={(next) => {
            channels.replace((item) => item.id === next.id, next);
          }}
          onLeft={() => {
            onCloseSettings(true);
            refresh();
          }}
          onOpenChannel={onOpenChannel}
        />
      )}
    </section>
  );
}

function ChannelEntry({
  team,
  channel,
  onSettings,
  onChanged,
}: {
  readonly team: Team;
  readonly channel: Channel;
  readonly onSettings: () => void;
  readonly onChanged: (channel: Channel) => void;
}) {
  const t = useT(teamsMessages);
  const client = useChatClient();
  const navigate = useNavigate();
  const self = useSelfId();
  const view = useConversation(channel.isMember ? channel.id : undefined);
  const ownerName = useUserName(channel.ownerId);
  const [error, setError] = useState<string | null>(null);
  const [joining, setJoining] = useState(false);
  const name = channel.general ? t('general') : (channel.title ?? '');
  const access = {
    teamRole: team.role,
    isMember: channel.isMember,
    storedRole: view?.role,
    general: channel.general,
    visibility: channel.visibility,
  };

  async function join() {
    setJoining(true);
    setError(null);
    try {
      await client.joinChannel(channel.id);
      onChanged({ ...channel, isMember: true, memberCount: channel.memberCount + 1 });
      announce(t('joined', { name }));
      await navigate({
        to: '/teams/channel/$conversationId',
        params: { conversationId: channel.id },
      });
    } catch (failure) {
      const text = problemText(t, 'joinChannel', failure);
      setError(text);
      announce(text, 'assertive');
    } finally {
      setJoining(false);
    }
  }

  return (
    <li className="flex flex-col gap-1 rounded-md border border-line bg-surface px-3 py-2">
      <div className="flex flex-wrap items-center gap-2">
        <span className="flex min-w-0 flex-1 items-center gap-1.5">
          <span className="truncate font-semibold">{name}</span>
          {channel.visibility === 'private' ? (
            <span className="flex shrink-0 items-center gap-1 text-sm text-fg-muted [&_svg]:size-(--yk-size-icon-sm)">
              <Lock aria-hidden />
              {t('private')}
            </span>
          ) : null}
          {channel.archived ? (
            <span className="flex shrink-0 items-center gap-1 text-sm text-fg-muted [&_svg]:size-(--yk-size-icon-sm)">
              <Archive aria-hidden />
              {t('archived')}
            </span>
          ) : null}
        </span>
        {channel.isMember ? (
          <Link
            to="/teams/channel/$conversationId"
            params={{ conversationId: channel.id }}
            className="rounded-md border border-line-strong px-2 py-1 text-sm font-semibold hover:bg-hover"
          >
            {t('openChannel')}
          </Link>
        ) : canJoinChannel(access) ? (
          <Button
            size="sm"
            variant="primary"
            // The row's name is in the button's (P20 (gy) 1): rows of one page read apart.
            aria-label={t('joinChannelNamed', { name })}
            disabled={joining}
            onClick={() => void join()}
          >
            {t('join')}
          </Button>
        ) : null}
        <Button size="sm" aria-label={t('channelSettings', { name })} onClick={onSettings}>
          <Settings2 aria-hidden className="size-(--yk-size-icon-sm)" />
          {t('details')}
        </Button>
      </div>
      {channel.topic === undefined ? null : (
        <p className="text-sm whitespace-pre-wrap text-fg-muted">{channel.topic}</p>
      )}
      <p className="text-sm text-fg-muted">
        {t('memberCount', { count: channel.memberCount })}
        {channel.ownerId === undefined
          ? null
          : ` · ${t('ownedBy', { name: channel.ownerId === self ? t('you') : ownerName })}`}
        {channel.isMember ? ` · ${t('youAreMember')}` : ''}
        {!channel.isMember && channel.visibility === 'private' ? ` · ${t('ownerSeesPrivate')}` : ''}
      </p>
      {error === null ? null : <Banner tone="danger">{error}</Banner>}
    </li>
  );
}
