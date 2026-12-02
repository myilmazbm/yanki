import type { Team, TeamMember } from '@yanki/core';
import { MoreHorizontal, UserPlus } from 'lucide-react';
import { useState } from 'react';
import { useChatClient, useConnectionState, useSelfId, useUserName } from '../../data/index.ts';
import { usePaged } from '../../data/paged.ts';
import {
  announce,
  Avatar,
  Banner,
  Button,
  IconButton,
  Menu,
  MenuItem,
  Spinner,
  useT,
} from '../../ui/index.ts';
import { AddPeopleDialog, ConfirmDialog } from './dialogs.tsx';
import { teamsMessages } from './messages.ts';
import { loadProblemText } from './problems.ts';
import { canManageTeam } from './rules.ts';

/** The server's member page (`limit` 1–1,000). */
const MEMBER_PAGE = 200;

type Pending =
  | { readonly kind: 'remove'; readonly member: TeamMember; readonly name: string }
  | { readonly kind: 'role'; readonly member: TeamMember; readonly name: string };

/**
 * A team's members, paged (every team member may read them). The team owner adds people, removes
 * others and gives or takes the owner role; the last owner cannot be made a member (the server
 * refuses; the screen says why).
 */
export function TeamMembers({ team }: { readonly team: Team }) {
  const t = useT(teamsMessages);
  const client = useChatClient();
  const self = useSelfId();
  const online = useConnectionState() === 'online';
  const owner = canManageTeam(team.role);
  // Read again by itself when the connection returns after a read that failed without it.
  const members = usePaged<TeamMember>(
    `members:${team.id}`,
    (page) => client.teamsApi.members(team.id, page),
    MEMBER_PAGE,
  );
  const [adding, setAdding] = useState(false);
  const [pending, setPending] = useState<Pending | null>(null);
  const known = new Set(members.items.map((member) => member.userId));
  if (self !== null) known.add(self);

  return (
    <section aria-labelledby="team-members" className="flex max-w-3xl flex-col gap-3">
      <div className="flex items-center gap-2">
        <h2 id="team-members" className="min-w-0 flex-1 text-lg font-semibold">
          {t('tabMembers')}
        </h2>
        {owner ? (
          <Button
            size="sm"
            variant="primary"
            onClick={() => {
              setAdding(true);
            }}
          >
            <UserPlus aria-hidden className="size-(--yk-size-icon-sm)" />
            {t('addMembers')}
          </Button>
        ) : null}
      </div>
      {members.status === 'loading' ? <Spinner size="sm" label={t('loading')} /> : null}
      {members.status === 'failed' ? (
        <Banner
          tone="danger"
          action={
            <Button size="sm" onClick={members.refresh}>
              {t('retry')}
            </Button>
          }
        >
          {loadProblemText(t, members.error, online, 'membersLoadOffline')}
        </Banner>
      ) : null}
      <ul aria-label={t('membersOf', { name: team.name })} className="flex flex-col gap-0.5">
        {members.items.map((member) => (
          <MemberRow
            key={member.userId}
            member={member}
            self={member.userId === self}
            manage={owner && member.userId !== self}
            onRemove={(name) => {
              setPending({ kind: 'remove', member, name });
            }}
            onRole={(name) => {
              setPending({ kind: 'role', member, name });
            }}
          />
        ))}
      </ul>
      {members.hasMore ? (
        <Button
          size="sm"
          className="self-start"
          disabled={members.status === 'more'}
          onClick={members.loadMore}
        >
          {members.status === 'more' ? t('loading') : t('loadMore')}
        </Button>
      ) : null}
      {owner ? (
        <AddPeopleDialog
          title={t('addTeamMembersTitle', { name: team.name })}
          description={t('addTeamMembersBody')}
          action="addTeamMembers"
          exclude={known}
          open={adding}
          onOpenChange={setAdding}
          onAdd={async (userIds) => {
            const added = await client.teamsApi.addMembers(team.id, userIds);
            members.refresh();
            return added.length;
          }}
        />
      ) : null}
      {pending === null ? null : (
        <ConfirmDialog
          open
          onOpenChange={(open) => {
            if (!open) setPending(null);
          }}
          title={
            pending.kind === 'remove'
              ? t('removeFromTeamTitle', { name: pending.name })
              : pending.member.role === 'owner'
                ? t('makeMemberTitle', { name: pending.name })
                : t('makeOwnerTitle', { name: pending.name })
          }
          description={
            pending.kind === 'remove'
              ? t('removeFromTeamBody', { name: pending.name, team: team.name })
              : pending.member.role === 'owner'
                ? t('makeMemberBody', { name: pending.name, team: team.name })
                : t('makeOwnerBody', { name: pending.name, team: team.name })
          }
          confirm={pending.kind === 'remove' ? t('remove') : t('changeRole')}
          danger={pending.kind === 'remove'}
          action={pending.kind === 'remove' ? 'removeTeamMember' : 'setTeamRole'}
          onConfirm={async () => {
            if (pending.kind === 'remove') {
              await client.teamsApi.removeMember(team.id, pending.member.userId);
              announce(t('removedFrom', { name: pending.name }));
            } else {
              const role = pending.member.role === 'owner' ? 'member' : 'owner';
              await client.teamsApi.setRole(team.id, pending.member.userId, role);
              announce(t('roleChanged', { name: pending.name }));
            }
            members.refresh();
          }}
        />
      )}
    </section>
  );
}

function MemberRow({
  member,
  self,
  manage,
  onRemove,
  onRole,
}: {
  readonly member: TeamMember;
  readonly self: boolean;
  readonly manage: boolean;
  readonly onRemove: (name: string) => void;
  readonly onRole: (name: string) => void;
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
        {t(member.role === 'owner' ? 'roleOwner' : 'roleMember')}
      </span>
      {manage ? (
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
          <MenuItem
            onSelect={() => {
              onRole(name);
            }}
          >
            {member.role === 'owner' ? t('makeMember') : t('makeOwner')}
          </MenuItem>
          <MenuItem
            danger
            onSelect={() => {
              onRemove(name);
            }}
          >
            {t('removeFromTeam')}
          </MenuItem>
        </Menu>
      ) : null}
    </li>
  );
}
