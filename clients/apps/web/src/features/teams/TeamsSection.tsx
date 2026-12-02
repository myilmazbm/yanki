import { Link, Outlet, useNavigate } from '@tanstack/react-router';
import type { ChatState, TeamView } from '@yanki/core';
import { useChatClient, useChatSelector, useOptionalChatClient } from '@yanki/hooks';
import { Archive, ChevronDown, ChevronRight, Lock, Plus, Settings2, Users } from 'lucide-react';
import { useEffect, useState } from 'react';
import {
  useConnectionState,
  useConversation,
  useConversationName,
  useM3Gate,
} from '../../data/index.ts';
import { SectionLayout } from '../../shell/SectionLayout.tsx';
import { Badge, Banner, Button, cx, IconButton, Spinner, useT } from '../../ui/index.ts';
import { CreateTeamDialog } from './dialogs.tsx';
import { teamsMessages } from './messages.ts';

/**
 * The Teams section (`/teams`, K4): the caller's teams in the list pane, each with its General
 * channel and the channels the caller is a member of (the engine keeps this tree and refreshes it
 * on its hints); the team's page in the main pane (the child route). Below feature level 3 the
 * server has no teams: the section says so instead of failing.
 */
export function TeamsSection() {
  const t = useT(teamsMessages);
  const client = useOptionalChatClient();
  if (client === null) {
    return (
      <SectionLayout
        listLabel={t('sectionLabel')}
        list={<Spinner size="sm" label={t('loading')} className="m-4" />}
        main={null}
      />
    );
  }
  return <ReadySection />;
}

function ReadySection() {
  const t = useT(teamsMessages);
  const gate = useM3Gate();
  if (gate !== 'open') {
    return (
      <SectionLayout
        listLabel={t('sectionLabel')}
        list={
          <div className="flex flex-col gap-3 p-3">
            <h2 className="text-lg font-semibold">{t('sectionTitle')}</h2>
            {gate === 'closed' ? (
              <Banner tone="info">{t('unavailable')}</Banner>
            ) : (
              <Spinner size="sm" label={t('loading')} />
            )}
          </div>
        }
        main={null}
      />
    );
  }
  return <SectionLayout listLabel={t('sectionLabel')} list={<TeamTree />} main={<Outlet />} />;
}

const teamsOf = (state: ChatState): readonly TeamView[] => state.teams;

/** The list pane: the teams, each expandable to its channels. */
function TeamTree() {
  const t = useT(teamsMessages);
  const teams = useChatSelector(teamsOf);
  const [creating, setCreating] = useState(false);
  const [collapsed, setCollapsed] = useState<ReadonlySet<string>>(new Set());
  return (
    <div className="flex h-full flex-col">
      <div className="flex h-12 shrink-0 items-center gap-1 px-3">
        <h2 className="min-w-0 flex-1 truncate text-lg font-semibold">{t('sectionTitle')}</h2>
        <IconButton
          label={t('createTeam')}
          icon={<Plus aria-hidden />}
          size="sm"
          onClick={() => {
            setCreating(true);
          }}
        />
      </div>
      {teams.length === 0 ? (
        <NoTeamsYet />
      ) : (
        <ul aria-label={t('teamsList')} className="flex flex-col gap-1 px-1.5 pb-3">
          {teams.map((team) => (
            <TeamNode
              key={team.team.id}
              team={team}
              expanded={!collapsed.has(team.team.id)}
              onToggle={() => {
                setCollapsed((previous) => {
                  const next = new Set(previous);
                  if (next.has(team.team.id)) next.delete(team.team.id);
                  else next.add(team.team.id);
                  return next;
                });
              }}
            />
          ))}
        </ul>
      )}
      <CreateTeamDialog open={creating} onOpenChange={setCreating} />
    </div>
  );
}

/**
 * The tree is empty: the teams are not held on the device, so an empty list says nothing until
 * they were read in this session (a reload at a remembered level opens the section before the
 * first `/sync`, offline too). "Not in a team" is shown only after a read answered empty; offline
 * the section says the teams come with the connection; a failed read offers another.
 */
function NoTeamsYet() {
  const t = useT(teamsMessages);
  const client = useChatClient();
  const connection = useConnectionState();
  const online = connection === 'online';
  const [attempt, setAttempt] = useState(0);
  const [result, setResult] = useState<{ readonly attempt: number; readonly ok: boolean } | null>(
    null,
  );
  useEffect(() => {
    if (!online) return undefined;
    let live = true;
    client.refreshTeams().then(
      () => {
        if (live) setResult({ attempt, ok: true });
      },
      () => {
        if (live) setResult({ attempt, ok: false });
      },
    );
    return () => {
      live = false;
    };
  }, [client, online, attempt]);
  if (connection === 'offline')
    return <p className="p-4 text-sm text-fg-muted">{t('teamsOffline')}</p>;
  if (!online || result?.attempt !== attempt) {
    return <Spinner size="sm" label={t('loading')} className="m-4" />;
  }
  if (result.ok) return <p className="p-4 text-sm text-fg-muted">{t('noTeams')}</p>;
  return (
    <div className="flex flex-col items-start gap-2 p-4">
      <p className="text-sm text-fg-muted">{t('teamsFailed')}</p>
      <Button
        size="sm"
        onClick={() => {
          setAttempt((n) => n + 1);
        }}
      >
        {t('retry')}
      </Button>
    </div>
  );
}

function TeamNode({
  team,
  expanded,
  onToggle,
}: {
  readonly team: TeamView;
  readonly expanded: boolean;
  readonly onToggle: () => void;
}) {
  const t = useT(teamsMessages);
  const { id, name } = team.team;
  const groupId = `team-${id}`;
  return (
    <li className="flex flex-col">
      <div className="flex items-center gap-0.5">
        <IconButton
          label={t(expanded ? 'collapseTeam' : 'expandTeam', { name })}
          icon={expanded ? <ChevronDown aria-hidden /> : <ChevronRight aria-hidden />}
          size="sm"
          tooltip={false}
          aria-expanded={expanded}
          aria-controls={groupId}
          onClick={onToggle}
        />
        <Link
          to="/teams/$teamId"
          params={{ teamId: id }}
          activeOptions={{ includeSearch: false }}
          className="focus-inset flex min-w-0 flex-1 items-center gap-2 rounded-md px-2 py-1.5 font-semibold text-fg hover:bg-hover aria-[current=page]:selected-row"
        >
          <Users aria-hidden className="size-(--yk-size-icon-sm) shrink-0 text-fg-muted" />
          <span className="truncate">{name}</span>
        </Link>
      </div>
      {expanded ? (
        <ul id={groupId} aria-label={t('channelsOf', { name })} className="flex flex-col ps-7">
          {team.channelIds.map((channelId) => (
            <ChannelRow key={channelId} teamId={id} channelId={channelId} />
          ))}
          <li>
            <Link
              to="/teams/$teamId"
              params={{ teamId: id }}
              search={{}}
              className="focus-inset block rounded-md px-2 py-1 text-sm text-accent-fg hover:bg-hover"
            >
              {t('browseChannels')}
            </Link>
          </li>
        </ul>
      ) : null}
    </li>
  );
}

/**
 * One channel the caller is in: opens in this section's main pane, beside the tree
 * (`/teams/channel/<id>`, K3), and is marked while open.
 */
function ChannelRow({
  teamId,
  channelId,
}: {
  readonly teamId: string;
  readonly channelId: string;
}) {
  const t = useT(teamsMessages);
  const navigate = useNavigate();
  const view = useConversation(channelId);
  // Inside its team's tree a channel's name stands alone (P20 (fz)).
  const name = useConversationName(view, { inTeam: true });
  const unread = view === undefined || view.muted === true ? 0 : Number(view.unread);
  const mentions = view?.mentionCount ?? 0;
  return (
    <li className="group flex items-center">
      <Link
        to="/teams/channel/$conversationId"
        params={{ conversationId: channelId }}
        activeOptions={{ includeSearch: false }}
        className="focus-inset flex min-w-0 flex-1 items-center gap-1.5 rounded-md px-2 py-1 text-md text-fg hover:bg-hover aria-[current=page]:selected-row"
      >
        <span className={cx('min-w-0 flex-1 truncate', unread > 0 && 'font-semibold')}>{name}</span>
        {view?.visibility === 'private' ? (
          <span className="flex shrink-0 text-fg-muted [&_svg]:size-(--yk-size-icon-sm)">
            <Lock aria-hidden />
            <span className="sr-only">{t('private')}</span>
          </span>
        ) : null}
        {view?.archived === true ? (
          <span className="flex shrink-0 text-fg-muted [&_svg]:size-(--yk-size-icon-sm)">
            <Archive aria-hidden />
            <span className="sr-only">{t('archived')}</span>
          </span>
        ) : null}
        {mentions > 0 ? (
          <Badge count={mentions} label={t('mentions', { count: mentions })} />
        ) : unread > 0 ? (
          <Badge count={unread} label={t('unread', { count: unread })} tone="neutral" />
        ) : null}
      </Link>
      <IconButton
        label={t('channelSettings', { name })}
        icon={<Settings2 aria-hidden />}
        size="sm"
        onClick={() => {
          void navigate({
            to: '/teams/$teamId',
            params: { teamId },
            search: { channel: channelId },
          });
        }}
      />
    </li>
  );
}

/** `/teams` with no team open. */
export function NoTeam() {
  const t = useT(teamsMessages);
  return (
    <div className="flex h-full flex-col items-center justify-center gap-3 p-6 text-fg-muted">
      <Users aria-hidden className="size-(--yk-size-control-lg)" />
      <p className="text-md">{t('chooseTeam')}</p>
    </div>
  );
}
