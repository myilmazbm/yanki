import { Link, useNavigate } from '@tanstack/react-router';
import type { Channel, ConversationMember, Team } from '@yanki/core';
import { MoreHorizontal, UserPlus } from 'lucide-react';
import { useCallback, useEffect, useState } from 'react';
import type { ReactNode } from 'react';
import {
  isHttpAnswer,
  nameWithTeam,
  useChatClient,
  useConnectionState,
  useConversation,
  useRetryOnReconnect,
  useSelfId,
  useUserName,
} from '../../data/index.ts';
import {
  announce,
  Avatar,
  Banner,
  Button,
  Dialog,
  IconButton,
  Menu,
  MenuItem,
  Spinner,
  TextField,
  useT,
} from '../../ui/index.ts';
import { AddPeopleDialog, ConfirmDialog, MAX_DESCRIPTION, TextArea } from './dialogs.tsx';
import { teamsMessages } from './messages.ts';
import type { TeamsTranslate } from './messages.ts';
import { loadProblemText, problemText } from './problems.ts';
import type { TeamAction } from './problems.ts';
import {
  NameCheckFailed,
  readTeamChannels,
  SameNamedChannelBanner,
  useChannelName,
  useKnownChannels,
} from './sameName.tsx';
import {
  canArchiveChannel,
  canEditChannel,
  canJoinChannel,
  canLeaveChannel,
  canManageChannelMembers,
  canReadChannel,
  canRenameChannel,
  canSetChannelAdmins,
  effectiveChannelRole,
  isManageableMember,
  sameNamedChannel,
} from './rules.ts';
import type { ChannelAccess } from './rules.ts';

type Confirm =
  | { readonly kind: 'archive' | 'unarchive' | 'leave' }
  | {
      readonly kind: 'remove' | 'admin' | 'unadmin';
      readonly userId: string;
      readonly name: string;
    };

/**
 * A channel's details and the controls its rule table gives the caller (docs/protocol.md
 * "Takımlar ve kanallar"): name and topic, archive, the member list with adding, removing and the
 * channel admin role, joining and leaving. A team owner who is not a member of a private channel
 * sees its name, topic, owner, member count and archive state and may rename or archive it; its
 * members and messages stay with its members (P4).
 */
export function ChannelDialog({
  team,
  channel,
  known,
  open,
  onOpenChange,
  onChanged,
  onLeft,
  onOpenChannel,
}: {
  readonly team: Team;
  readonly channel: Channel;
  /** The team page's channel list: what the duplicate rule knows of the team (P20 (gy) 1). */
  readonly known: readonly Channel[];
  readonly open: boolean;
  readonly onOpenChange: (open: boolean) => void;
  readonly onChanged: (channel: Channel) => void;
  readonly onLeft: () => void;
  /** Replaces the "open the channel" link's own navigation (details opened for the conversation). */
  readonly onOpenChannel?: (() => void) | undefined;
}) {
  const t = useT(teamsMessages);
  const client = useChatClient();
  const navigate = useNavigate();
  const self = useSelfId();
  const view = useConversation(channel.isMember ? channel.id : undefined);
  const ownerName = useUserName(channel.ownerId);
  const name = channel.general ? t('general') : (channel.title ?? '');
  const access: ChannelAccess = {
    teamRole: team.role,
    isMember: channel.isMember,
    storedRole: view?.role,
    general: channel.general,
    visibility: channel.visibility,
  };
  const role = effectiveChannelRole(access);
  const [title, setTitle] = useState(channel.title ?? '');
  const [topic, setTopic] = useState(channel.topic ?? '');
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [confirm, setConfirm] = useState<Confirm | null>(null);
  const [adding, setAdding] = useState(false);
  const members = useChannelMembers(channel.id, canReadChannel(access) && open);
  const online = useConnectionState() === 'online';
  const shownName = useChannelName();
  /** The team's list as the last save read it (newer than the page's). */
  const [fresh, setFresh] = useState<readonly Channel[]>([]);
  const channels = useKnownChannels(team.id, [fresh, known]);
  const renaming = canRenameChannel(access) && title.trim() !== (channel.title ?? '');
  // A rename runs the create dialog's check (P20 (gy) 1): the channel's own name is never in the
  // way, so a change of case or spacing alone is a rename like any other.
  const namesake = renaming
    ? sameNamedChannel(
        title,
        channels.filter((other) => other.id !== channel.id),
        t('general'),
      )
    : undefined;

  const topicTooLong = Array.from(topic.trim()).length > MAX_DESCRIPTION;
  const changed =
    (!channel.general && title.trim() !== (channel.title ?? '')) ||
    topic.trim() !== (channel.topic ?? '');

  async function act(action: TeamAction, work: () => Promise<void>): Promise<void> {
    setError(null);
    try {
      await work();
    } catch (failure) {
      const text = problemText(t, action, failure);
      setError(text);
      announce(text, 'assertive');
      throw failure;
    }
  }

  async function save() {
    if (!changed || topicTooLong || (!channel.general && title.trim() === '')) return;
    if (namesake !== undefined) return;
    setError(null);
    setSaving(true);
    try {
      if (renaming) {
        // The page's list may be a minute old: the team's list is read again before renaming.
        let now: readonly Channel[];
        try {
          now = await readTeamChannels(client, team.id);
        } catch (failure) {
          const text = failure instanceof NameCheckFailed ? t('nameCheckFailed') : t('failed');
          setError(text);
          announce(text, 'assertive');
          return;
        }
        const found = sameNamedChannel(
          title,
          now.filter((other) => other.id !== channel.id),
          t('general'),
        );
        setFresh(now);
        if (found !== undefined) {
          announce(t('channelExists', { name: shownName(found) }), 'assertive');
          return;
        }
      }
      await act('editChannel', async () => {
        const next = await client.teamsApi.updateChannel(channel.id, {
          ...(channel.general || title.trim() === channel.title ? {} : { title: title.trim() }),
          ...(topic.trim() === (channel.topic ?? '') ? {} : { topic: topic.trim() }),
        });
        onChanged(next);
        announce(t('saved'));
      });
    } catch {
      // Told in the dialog.
    } finally {
      setSaving(false);
    }
  }

  const memberIds = new Set((members.list ?? []).map((member) => member.userId));

  return (
    <Dialog
      open={open}
      onOpenChange={onOpenChange}
      // The page behind the dialog names the team, but the open dialog hides it (P20 (fz)).
      title={nameWithTeam(t('channelDetailsTitle', { name }), team.name)}
      size="md"
    >
      <div className="flex flex-col gap-4">
        <dl className="flex flex-col gap-1 text-md">
          <Fact label={t('visibility')}>
            {t(channel.visibility === 'private' ? 'private' : 'public')}
          </Fact>
          <Fact label={t('state')}>{t(channel.archived ? 'archivedState' : 'activeState')}</Fact>
          <Fact label={t('owner')}>
            {channel.ownerId === undefined
              ? t('noOwner')
              : channel.ownerId === self
                ? t('you')
                : ownerName}
          </Fact>
          <Fact label={t('members')}>{t('memberCount', { count: channel.memberCount })}</Fact>
          <Fact label={t('yourRole')}>
            {role === undefined
              ? t('notMember')
              : t(role === 'owner' ? 'roleOwner' : role === 'admin' ? 'roleAdmin' : 'roleMember')}
          </Fact>
        </dl>
        {channel.archived ? <Banner tone="info">{t('archivedNote')}</Banner> : null}
        {!channel.isMember && channel.visibility === 'private' ? (
          <Banner tone="info">{t('ownerPrivateNote')}</Banner>
        ) : null}

        <div className="flex flex-wrap gap-2">
          {channel.isMember ? (
            <Link
              to="/teams/channel/$conversationId"
              params={{ conversationId: channel.id }}
              className="rounded-md border border-line-strong px-3 py-1.5 text-md font-semibold hover:bg-hover"
              onClick={(event) => {
                // A click that opens another tab or window keeps the link's own behaviour.
                if (
                  onOpenChannel === undefined ||
                  event.button !== 0 ||
                  event.metaKey ||
                  event.ctrlKey ||
                  event.shiftKey ||
                  event.altKey
                )
                  return;
                event.preventDefault();
                onOpenChannel();
              }}
            >
              {t('openChannel')}
            </Link>
          ) : null}
          {canJoinChannel(access) ? (
            <Button
              variant="primary"
              onClick={() => {
                void act('joinChannel', async () => {
                  await client.joinChannel(channel.id);
                  onChanged({ ...channel, isMember: true, memberCount: channel.memberCount + 1 });
                  announce(t('joined', { name }));
                  await navigate({
                    to: '/teams/channel/$conversationId',
                    params: { conversationId: channel.id },
                  });
                }).catch(() => undefined);
              }}
            >
              {t('join')}
            </Button>
          ) : null}
          {canArchiveChannel(access) ? (
            <Button
              onClick={() => {
                setConfirm({ kind: channel.archived ? 'unarchive' : 'archive' });
              }}
            >
              {t(channel.archived ? 'unarchive' : 'archive')}
            </Button>
          ) : null}
          {canLeaveChannel(access) ? (
            <Button
              onClick={() => {
                setConfirm({ kind: 'leave' });
              }}
            >
              {t('leaveChannel')}
            </Button>
          ) : null}
        </div>

        {canEditChannel(access) ? (
          <form
            className="flex flex-col gap-3"
            aria-label={t('editChannel')}
            onSubmit={(event) => {
              event.preventDefault();
              void save();
            }}
          >
            {canRenameChannel(access) ? (
              <TextField
                label={t('channelName')}
                value={title}
                required
                onChange={(event) => {
                  setTitle(event.currentTarget.value);
                }}
              />
            ) : null}
            {namesake === undefined ? null : (
              <SameNamedChannelBanner
                team={team}
                channel={namesake}
                text={t('channelExists', { name: shownName(namesake) })}
                // Leaving the team page closes the dialog with it.
                onLeave={() => undefined}
              />
            )}
            <TextArea
              label={t('channelTopic')}
              value={topic}
              max={MAX_DESCRIPTION}
              onChange={setTopic}
            />
            <div className="flex items-center gap-2">
              <Button
                type="submit"
                variant="primary"
                disabled={!changed || saving || topicTooLong || namesake !== undefined}
              >
                {t('save')}
              </Button>
              {saving ? <Spinner size="sm" label={t('saving')} /> : null}
            </div>
          </form>
        ) : channel.topic === undefined ? null : (
          <p className="text-md whitespace-pre-wrap">{channel.topic}</p>
        )}

        {error === null ? null : <Banner tone="danger">{error}</Banner>}

        {canReadChannel(access) ? (
          <section aria-labelledby="channel-members" className="flex flex-col gap-2">
            <div className="flex items-center gap-2">
              <h3 id="channel-members" className="min-w-0 flex-1 text-md font-semibold">
                {t('members')}
              </h3>
              {canManageChannelMembers(access) ? (
                <Button
                  size="sm"
                  onClick={() => {
                    setAdding(true);
                  }}
                >
                  <UserPlus aria-hidden className="size-(--yk-size-icon-sm)" />
                  {t('addMembers')}
                </Button>
              ) : null}
            </div>
            {members.list === undefined ? (
              members.error !== undefined ? (
                <Banner
                  tone="danger"
                  action={
                    <Button size="sm" onClick={members.reload}>
                      {t('retry')}
                    </Button>
                  }
                >
                  {loadProblemText(t, members.error, online, 'membersLoadOffline')}
                </Banner>
              ) : (
                <Spinner size="sm" label={t('loading')} />
              )
            ) : (
              <ul aria-label={t('membersOf', { name })} className="flex flex-col gap-0.5">
                {members.list.map((member) => (
                  <ChannelMemberRow
                    key={member.userId}
                    member={member}
                    self={member.userId === self}
                    canRemove={canManageChannelMembers(access) && isManageableMember(member, self)}
                    canSetAdmin={canSetChannelAdmins(access) && isManageableMember(member, self)}
                    onConfirm={setConfirm}
                  />
                ))}
              </ul>
            )}
          </section>
        ) : null}
      </div>

      {canManageChannelMembers(access) ? (
        <AddPeopleDialog
          title={t('addChannelMembersTitle', { name })}
          description={t('addChannelMembersBody')}
          action="addChannelMembers"
          exclude={memberIds}
          open={adding}
          onOpenChange={setAdding}
          onAdd={async (userIds) => {
            const result = await client.teamsApi.addChannelMembers(channel.id, userIds);
            onChanged({ ...channel, memberCount: channel.memberCount + result.added.length });
            members.reload();
            return result.added.length;
          }}
        />
      ) : null}

      {confirm === null ? null : (
        <ConfirmDialog
          open
          onOpenChange={(next) => {
            if (!next) setConfirm(null);
          }}
          title={confirmTitle(t, confirm, name)}
          description={confirmBody(t, confirm, name, view?.role === 'owner')}
          confirm={confirmButton(t, confirm)}
          danger={confirm.kind !== 'unarchive' && confirm.kind !== 'admin'}
          action={
            confirm.kind === 'archive' || confirm.kind === 'unarchive'
              ? 'archiveChannel'
              : confirm.kind === 'leave'
                ? 'leaveChannel'
                : confirm.kind === 'remove'
                  ? 'removeChannelMember'
                  : 'setChannelRole'
          }
          onConfirm={async () => {
            switch (confirm.kind) {
              case 'archive':
              case 'unarchive': {
                const next = await client.teamsApi.updateChannel(channel.id, {
                  archived: confirm.kind === 'archive',
                });
                onChanged(next);
                announce(t(confirm.kind === 'archive' ? 'archivedDone' : 'unarchivedDone'));
                break;
              }
              case 'leave':
                await client.teamsApi.leaveChannel(channel.id);
                announce(t('leftChannel', { name }));
                onLeft();
                break;
              case 'remove':
                await client.teamsApi.removeChannelMember(channel.id, confirm.userId);
                onChanged({ ...channel, memberCount: Math.max(0, channel.memberCount - 1) });
                announce(t('removedFrom', { name: confirm.name }));
                members.reload();
                break;
              case 'admin':
              case 'unadmin':
                await client.teamsApi.setChannelRole(
                  channel.id,
                  confirm.userId,
                  confirm.kind === 'admin' ? 'admin' : 'member',
                );
                announce(t('roleChanged', { name: confirm.name }));
                members.reload();
                break;
            }
          }}
        />
      )}
    </Dialog>
  );
}

type Translate = TeamsTranslate;

/** One line of the details: a term and its value. */
function Fact({ label, children }: { readonly label: string; readonly children: ReactNode }) {
  return (
    <div className="flex gap-4">
      <dt className="w-32 shrink-0 text-fg-muted">{label}</dt>
      <dd className="min-w-0">{children}</dd>
    </div>
  );
}

function confirmTitle(t: Translate, confirm: Confirm, channel: string): string {
  switch (confirm.kind) {
    case 'archive':
      return t('archiveTitle', { name: channel });
    case 'unarchive':
      return t('unarchiveTitle', { name: channel });
    case 'leave':
      return t('leaveChannelTitle', { name: channel });
    case 'remove':
      return t('removeFromChannelTitle', { name: confirm.name });
    case 'admin':
      return t('makeAdminTitle', { name: confirm.name });
    case 'unadmin':
      return t('removeAdminTitle', { name: confirm.name });
  }
}

function confirmBody(t: Translate, confirm: Confirm, channel: string, owner: boolean): string {
  switch (confirm.kind) {
    case 'archive':
      return t('archiveBody', { name: channel });
    case 'unarchive':
      return t('unarchiveBody', { name: channel });
    case 'leave':
      return owner
        ? t('leaveChannelOwnerBody', { name: channel })
        : t('leaveChannelBody', { name: channel });
    case 'remove':
      return t('removeFromChannelBody', { name: confirm.name, channel });
    case 'admin':
      return t('makeAdminBody', { name: confirm.name, channel });
    case 'unadmin':
      return t('removeAdminBody', { name: confirm.name, channel });
  }
}

function confirmButton(t: Translate, confirm: Confirm): string {
  switch (confirm.kind) {
    case 'archive':
      return t('archive');
    case 'unarchive':
      return t('unarchive');
    case 'leave':
      return t('leaveChannel');
    case 'remove':
      return t('remove');
    case 'admin':
    case 'unadmin':
      return t('changeRole');
  }
}

function ChannelMemberRow({
  member,
  self,
  canRemove,
  canSetAdmin,
  onConfirm,
}: {
  readonly member: ConversationMember;
  readonly self: boolean;
  readonly canRemove: boolean;
  readonly canSetAdmin: boolean;
  readonly onConfirm: (confirm: Confirm) => void;
}) {
  const t = useT(teamsMessages);
  const name = useUserName(member.userId);
  return (
    <li className="flex items-center gap-3 rounded-md px-2 py-1.5 hover:bg-hover">
      <Avatar name={name} size="sm" />
      <span className="min-w-0 flex-1 truncate">
        {name}
        {self ? <span className="text-fg-muted"> ({t('you')})</span> : null}
      </span>
      <span className="text-sm text-fg-muted">
        {t(
          member.role === 'owner'
            ? 'roleOwner'
            : member.role === 'admin'
              ? 'roleAdmin'
              : 'roleMember',
        )}
      </span>
      {canRemove || canSetAdmin ? (
        <Menu
          align="end"
          trigger={
            <IconButton
              label={t('memberActions', { name })}
              icon={<MoreHorizontal aria-hidden />}
              size="sm"
            />
          }
        >
          {canSetAdmin ? (
            <MenuItem
              onSelect={() => {
                onConfirm({
                  kind: member.role === 'admin' ? 'unadmin' : 'admin',
                  userId: member.userId,
                  name,
                });
              }}
            >
              {member.role === 'admin' ? t('removeAdmin') : t('makeAdmin')}
            </MenuItem>
          ) : null}
          {canRemove ? (
            <MenuItem
              danger
              onSelect={() => {
                onConfirm({ kind: 'remove', userId: member.userId, name });
              }}
            >
              {t('removeFromChannel')}
            </MenuItem>
          ) : null}
        </Menu>
      ) : null}
    </li>
  );
}

/**
 * The channel's member list (the M2 route; members only), read when the dialog opens, after a
 * change, and again when the connection returns after a read that failed without an answer of the
 * server (the dialog may have opened offline; P20 (ha) 5). The group dialog retries any failure;
 * which of the two rules holds is open for the lead.
 */
function useChannelMembers(channelId: string, enabled: boolean) {
  const client = useChatClient();
  const [list, setList] = useState<readonly ConversationMember[] | undefined>();
  const [error, setError] = useState<unknown>();
  const [round, setRound] = useState(0);
  useEffect(() => {
    if (!enabled) return undefined;
    let live = true;
    client.members(channelId).then(
      (result) => {
        if (!live) return;
        setList(result.members);
        setError(undefined);
      },
      (failure: unknown) => {
        if (live) setError(failure ?? new Error('members'));
      },
    );
    return () => {
      live = false;
    };
  }, [client, channelId, enabled, round]);
  const reload = useCallback(() => {
    setError(undefined);
    setRound((value) => value + 1);
  }, []);
  useRetryOnReconnect(() => {
    if (enabled && error !== undefined && !isHttpAnswer(error)) reload();
  });
  return { list, error, reload };
}
