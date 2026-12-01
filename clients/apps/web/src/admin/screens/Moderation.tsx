import type { AdminTeam, Channel, ConversationMember, DirectoryUser } from '@yanki/core';
import { ArrowLeft, Lock } from 'lucide-react';
import { useId, useState } from 'react';
import { useUserName } from '../../data/index.ts';
import { UserPicker } from '../../data/people/UserPicker.tsx';
import { parseMessageLink } from '../../data/messageLink.ts';
import { usePaged } from '../../data/paged.ts';
import { Banner, Button, IconButton, useT } from '../../ui/index.ts';
import { useAdminApi } from '../api.ts';
import { adminMessages } from '../messages.ts';
import type { AdminTranslate } from '../messages.ts';
import { ConfirmAction, DataTable, PagedStatus, ScreenHeader, useAdminFormat } from '../parts.tsx';
import { UserCell } from './records.tsx';

/**
 * Moderation of teams and channels (K10, K11 (a)): every team, its channels (private ones with
 * name, owner, member count and archive state only), archiving, removing members, assigning an
 * owner to a team that has none, and removing a message by its link. The panel never offers a
 * message, a private channel's topic or its member list (the API returns none of them).
 */
export function ModerationScreen() {
  const t = useT(adminMessages);
  const api = useAdminApi();
  const f = useAdminFormat();
  const [team, setTeam] = useState<AdminTeam | null>(null);
  const [round, setRound] = useState(0);
  const teams = usePaged<AdminTeam>(`teams:${String(round)}`, (page) => api.teams(page), 100);
  if (team !== null)
    return (
      <TeamModeration
        team={team}
        onBack={() => {
          setTeam(null);
          setRound((value) => value + 1);
        }}
      />
    );
  return (
    <section className="flex flex-col gap-4">
      <ScreenHeader
        title={t('moderationTitle')}
        description={t('moderationHint')}
        onRefresh={() => {
          setRound((value) => value + 1);
        }}
      />
      <MessageRemoval />
      <h3 className="text-md font-semibold">{t('teamsHeading')}</h3>
      <PagedStatus paged={teams}>
        <DataTable<AdminTeam>
          caption={t('teamsHeading')}
          rows={teams.items}
          rowKey={(row) => row.id}
          columns={[
            { header: t('colName'), cell: (row) => row.name },
            {
              header: t('colOwners'),
              numeric: true,
              cell: (row) =>
                Number(row.ownerCount) === 0 ? (
                  <span className="font-semibold text-danger-fg">{t('ownerless')}</span>
                ) : (
                  f.number(row.ownerCount)
                ),
            },
            { header: t('colMembers'), numeric: true, cell: (row) => f.number(row.memberCount) },
            {
              header: t('colActions'),
              cell: (row) => (
                <Button
                  size="sm"
                  onClick={() => {
                    setTeam(row);
                  }}
                >
                  {t('manage')}
                </Button>
              ),
            },
          ]}
        />
      </PagedStatus>
    </section>
  );
}

/** A message removed as administrator, named by the link a participant copied (P20 (b)). */
function MessageRemoval() {
  const t = useT(adminMessages);
  const api = useAdminApi();
  const [link, setLink] = useState('');
  const [confirming, setConfirming] = useState(false);
  const [done, setDone] = useState<string | null>(null);
  const fieldId = useId();
  const target = parseMessageLink(link);
  return (
    <form
      aria-labelledby={`${fieldId}-title`}
      className="flex flex-col gap-2 rounded-md border border-line bg-surface p-3"
      onSubmit={(event) => {
        event.preventDefault();
        if (target !== undefined) setConfirming(true);
      }}
    >
      <h3 id={`${fieldId}-title`} className="text-md font-semibold">
        {t('removeMessageTitle')}
      </h3>
      <label htmlFor={fieldId} className="text-sm text-fg-muted">
        {t('removeMessageHint')}
      </label>
      <div className="flex flex-wrap gap-2">
        <input
          id={fieldId}
          value={link}
          autoComplete="off"
          spellCheck={false}
          aria-invalid={link.trim() !== '' && target === undefined ? true : undefined}
          className="h-(--yk-size-control-md) min-w-0 flex-1 rounded-md border border-line-strong bg-surface px-2 font-mono text-sm aria-invalid:border-danger"
          onChange={(event) => {
            setLink(event.currentTarget.value);
            setDone(null);
          }}
        />
        <Button type="submit" variant="danger" disabled={target === undefined}>
          {t('removeMessage')}
        </Button>
      </div>
      {link.trim() !== '' && target === undefined ? (
        <p className="text-sm text-danger-fg">{t('linkUnreadable')}</p>
      ) : null}
      {target === undefined ? null : (
        <p className="text-sm text-fg-muted">
          {t('linkTarget', { conversation: target.conversationId, message: target.messageId })}
        </p>
      )}
      {done === null ? null : <Banner tone="info">{done}</Banner>}
      {target === undefined || !confirming ? null : (
        <ConfirmAction
          open
          onOpenChange={setConfirming}
          title={t('removeMessageConfirmTitle')}
          description={t('removeMessageConfirmBody')}
          confirm={t('removeMessage')}
          onConfirm={async () => {
            const answer = await api.removeMessage(target.conversationId, target.messageId);
            const text = t('messageRemoved', { rev: answer.rev.toString() });
            setDone(text);
            setLink('');
            return text;
          }}
        />
      )}
    </form>
  );
}

type Pending =
  | { kind: 'archive' | 'unarchive'; channel: Channel; name: string }
  | { kind: 'removeChannelMember'; channel: Channel; name: string; userId: string; person: string }
  | { kind: 'removeTeamMember'; userId: string; person: string }
  | { kind: 'assignOwner'; userId: string; person: string };

function channelName(t: AdminTranslate, channel: Channel): string {
  return channel.general ? t('general') : (channel.title ?? '');
}

function TeamModeration({
  team,
  onBack,
}: {
  readonly team: AdminTeam;
  readonly onBack: () => void;
}) {
  const t = useT(adminMessages);
  const api = useAdminApi();
  const f = useAdminFormat();
  const [round, setRound] = useState(0);
  const channels = usePaged<Channel>(
    `channels:${team.id}:${String(round)}`,
    (page) => api.teamChannels(team.id, page),
    100,
  );
  const members = usePaged<ConversationMember>(
    `members:${team.id}:${String(round)}`,
    (page) => api.members(team.id, page),
    200,
  );
  const [open, setOpen] = useState<Channel | null>(null);
  const [pending, setPending] = useState<Pending | null>(null);
  const [owner, setOwner] = useState<readonly DirectoryUser[]>([]);
  // The team row was read with the list; an owner assigned here is known without reading it again
  // (the admin API has no single-team read), so the block that assigns one goes.
  const [assigned, setAssigned] = useState(false);
  const ownerCount = assigned ? 1 : Number(team.ownerCount);
  const ownerless = ownerCount === 0;
  const refresh = () => {
    setRound((value) => value + 1);
  };

  return (
    <section className="flex flex-col gap-4">
      <div className="flex items-center gap-2">
        <IconButton
          label={t('backToTeams')}
          icon={<ArrowLeft aria-hidden />}
          size="sm"
          onClick={onBack}
        />
        <h2 className="min-w-0 flex-1 text-lg font-semibold">{team.name}</h2>
        <Button size="sm" onClick={refresh}>
          {t('refresh')}
        </Button>
      </div>
      <p className="text-sm text-fg-muted">
        {t('teamCounts', {
          owners: f.number(ownerCount),
          members: f.number(team.memberCount),
        })}
      </p>

      {ownerless ? (
        <div className="flex flex-col gap-2 rounded-md border border-line bg-surface p-3">
          <h3 className="text-md font-semibold">{t('assignOwnerTitle')}</h3>
          <p className="text-sm text-fg-muted">{t('assignOwnerHint')}</p>
          <div className="max-w-md">
            <UserPicker
              label={t('assignOwnerUser')}
              selected={owner}
              onSelectedChange={setOwner}
              single
            />
          </div>
          <Button
            variant="primary"
            className="self-start"
            disabled={owner.length === 0}
            onClick={() => {
              const [person] = owner;
              if (person !== undefined)
                setPending({ kind: 'assignOwner', userId: person.id, person: person.displayName });
            }}
          >
            {t('assignOwner')}
          </Button>
        </div>
      ) : null}

      <h3 className="text-md font-semibold">{t('channelsHeading')}</h3>
      <PagedStatus paged={channels}>
        <DataTable<Channel>
          caption={t('channelsHeading')}
          rows={channels.items}
          rowKey={(row) => row.id}
          columns={[
            {
              header: t('colName'),
              cell: (row) => (
                <span className="flex items-center gap-1">
                  {row.visibility === 'private' ? (
                    <Lock aria-hidden className="size-(--yk-size-icon-sm) text-fg-muted" />
                  ) : null}
                  {channelName(t, row)}
                </span>
              ),
            },
            {
              header: t('colVisibility'),
              cell: (row) => t(row.visibility === 'private' ? 'private' : 'public'),
            },
            { header: t('colState'), cell: (row) => t(row.archived ? 'archived' : 'active') },
            {
              header: t('colOwner'),
              cell: (row) =>
                row.ownerId === undefined ? t('noOwner') : <UserCell userId={row.ownerId} />,
            },
            { header: t('colMembers'), numeric: true, cell: (row) => f.number(row.memberCount) },
            {
              header: t('colTopic'),
              cell: (row) =>
                row.visibility === 'private' ? (
                  <span className="text-fg-muted">{t('privateTopicHidden')}</span>
                ) : (
                  (row.topic ?? t('none'))
                ),
            },
            {
              header: t('colActions'),
              cell: (row) => (
                <div className="flex flex-wrap gap-1">
                  {row.general ? null : (
                    <Button
                      size="sm"
                      onClick={() => {
                        setPending({
                          kind: row.archived ? 'unarchive' : 'archive',
                          channel: row,
                          name: channelName(t, row),
                        });
                      }}
                    >
                      {t(row.archived ? 'unarchive' : 'archive')}
                    </Button>
                  )}
                  {row.general ? null : (
                    <Button
                      size="sm"
                      aria-expanded={open?.id === row.id}
                      onClick={() => {
                        setOpen(open?.id === row.id ? null : row);
                      }}
                    >
                      {t('channelMembers')}
                    </Button>
                  )}
                </div>
              ),
            },
          ]}
        />
      </PagedStatus>
      {open === null ? null : (
        <ChannelMembers
          key={`${open.id}:${String(round)}`}
          team={team}
          channel={open}
          onRemove={(userId, person) => {
            setPending({
              kind: 'removeChannelMember',
              channel: open,
              name: channelName(t, open),
              userId,
              person,
            });
          }}
        />
      )}

      <h3 className="text-md font-semibold">{t('teamMembersHeading')}</h3>
      <PagedStatus paged={members}>
        <DataTable<ConversationMember>
          caption={t('teamMembersHeading')}
          rows={members.items}
          rowKey={(row) => row.userId}
          columns={[
            { header: t('colUser'), cell: (row) => <UserCell userId={row.userId} /> },
            {
              header: t('colRole'),
              cell: (row) => t(row.role === 'owner' ? 'roleOwner' : 'roleMember'),
            },
            {
              header: t('colActions'),
              cell: (row) => (
                <RemoveTeamMember
                  userId={row.userId}
                  onRemove={(person) => {
                    setPending({ kind: 'removeTeamMember', userId: row.userId, person });
                  }}
                />
              ),
            },
          ]}
        />
      </PagedStatus>

      {pending === null ? null : (
        <ConfirmAction
          open
          onOpenChange={(next) => {
            if (!next) setPending(null);
          }}
          danger={pending.kind !== 'unarchive' && pending.kind !== 'assignOwner'}
          title={pendingTitle(t, pending)}
          description={pendingBody(t, pending, team.name)}
          confirm={pendingButton(t, pending)}
          refused={pendingRefused(t, pending)}
          onConfirm={async () => {
            switch (pending.kind) {
              case 'archive':
              case 'unarchive':
                await api.setChannelArchived(pending.channel.id, pending.kind === 'archive');
                break;
              case 'removeChannelMember':
                await api.removeChannelMember(pending.channel.id, pending.userId);
                break;
              case 'removeTeamMember':
                await api.removeTeamMember(team.id, pending.userId);
                break;
              case 'assignOwner':
                await api.assignTeamOwner(team.id, pending.userId);
                setOwner([]);
                setAssigned(true);
                break;
            }
            refresh();
            return t('done');
          }}
        />
      )}
    </section>
  );
}

function RemoveTeamMember({
  userId,
  onRemove,
}: {
  userId: string;
  onRemove: (person: string) => void;
}) {
  const t = useT(adminMessages);
  const name = useUserName(userId);
  return (
    <Button
      size="sm"
      onClick={() => {
        onRemove(name);
      }}
    >
      {t('removeFromTeam')}
    </Button>
  );
}

/**
 * A channel's members for removal: the list of a public channel (open to the team anyway); for a
 * private one the list is closed to the administrator (K11 (a)) and the person is found in the
 * directory instead.
 */
function ChannelMembers({
  team,
  channel,
  onRemove,
}: {
  readonly team: AdminTeam;
  readonly channel: Channel;
  readonly onRemove: (userId: string, person: string) => void;
}) {
  const t = useT(adminMessages);
  const api = useAdminApi();
  const [person, setPerson] = useState<readonly DirectoryUser[]>([]);
  const name = channelName(t, channel);
  const members = usePaged<ConversationMember>(
    `channel-members:${channel.id}`,
    (page) =>
      channel.visibility === 'private'
        ? Promise.resolve({ items: [] })
        : api.members(team.id, { ...page, channelId: channel.id }),
    200,
  );
  return (
    <div className="flex flex-col gap-2 rounded-md border border-line bg-surface p-3">
      <h4 className="text-md font-semibold">{t('channelMembersOf', { name })}</h4>
      {channel.visibility === 'private' ? (
        <>
          <p className="text-sm text-fg-muted">{t('privateMembersClosed')}</p>
          <div className="max-w-md">
            <UserPicker
              label={t('removePersonUser')}
              selected={person}
              onSelectedChange={setPerson}
              single
            />
          </div>
          <Button
            variant="danger"
            className="self-start"
            disabled={person.length === 0}
            onClick={() => {
              const [chosen] = person;
              if (chosen !== undefined) onRemove(chosen.id, chosen.displayName);
            }}
          >
            {t('removeFromChannel')}
          </Button>
        </>
      ) : (
        <PagedStatus paged={members}>
          <DataTable<ConversationMember>
            caption={t('channelMembersOf', { name })}
            rows={members.items}
            rowKey={(row) => row.userId}
            columns={[
              { header: t('colUser'), cell: (row) => <UserCell userId={row.userId} /> },
              {
                header: t('colRole'),
                cell: (row) =>
                  t(
                    row.role === 'owner'
                      ? 'roleOwner'
                      : row.role === 'admin'
                        ? 'roleAdmin'
                        : 'roleMember',
                  ),
              },
              {
                header: t('colActions'),
                cell: (row) => <RemoveChannelMember userId={row.userId} onRemove={onRemove} />,
              },
            ]}
          />
        </PagedStatus>
      )}
    </div>
  );
}

function RemoveChannelMember({
  userId,
  onRemove,
}: {
  readonly userId: string;
  readonly onRemove: (userId: string, person: string) => void;
}) {
  const t = useT(adminMessages);
  const name = useUserName(userId);
  return (
    <Button
      size="sm"
      onClick={() => {
        onRemove(userId, name);
      }}
    >
      {t('removeFromChannel')}
    </Button>
  );
}

function pendingTitle(t: AdminTranslate, pending: Pending): string {
  switch (pending.kind) {
    case 'archive':
      return t('archiveTitle', { name: pending.name });
    case 'unarchive':
      return t('unarchiveTitle', { name: pending.name });
    case 'removeChannelMember':
      return t('removeFromChannelTitle', { person: pending.person, name: pending.name });
    case 'removeTeamMember':
      return t('removeFromTeamTitle', { person: pending.person });
    case 'assignOwner':
      return t('assignOwnerConfirmTitle', { person: pending.person });
  }
}

function pendingBody(t: AdminTranslate, pending: Pending, team: string): string {
  switch (pending.kind) {
    case 'archive':
      return t('archiveBody', { name: pending.name });
    case 'unarchive':
      return t('unarchiveBody', { name: pending.name });
    case 'removeChannelMember':
      return t('removeFromChannelBody', { person: pending.person, name: pending.name });
    case 'removeTeamMember':
      return t('removeFromTeamBody', { person: pending.person, team });
    case 'assignOwner':
      return t('assignOwnerConfirmBody', { person: pending.person, team });
  }
}

function pendingButton(t: AdminTranslate, pending: Pending): string {
  switch (pending.kind) {
    case 'archive':
      return t('archive');
    case 'unarchive':
      return t('unarchive');
    case 'removeChannelMember':
      return t('removeFromChannel');
    case 'removeTeamMember':
      return t('removeFromTeam');
    case 'assignOwner':
      return t('assignOwner');
  }
}

/** The store's rule behind a 403 of each write (docs/admin-api.md: one fixed refusal). */
function pendingRefused(t: AdminTranslate, pending: Pending): string {
  switch (pending.kind) {
    case 'archive':
    case 'unarchive':
      return t('refusedArchive');
    case 'removeChannelMember':
      return t('refusedChannelMember');
    case 'removeTeamMember':
      return t('problemRefused');
    case 'assignOwner':
      return t('refusedOwner');
  }
}
