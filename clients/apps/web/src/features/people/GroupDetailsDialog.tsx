import { useNavigate, useParams } from '@tanstack/react-router';
import { isYankiApiError } from '@yanki/core';
import type { ConversationMember, DirectoryUser } from '@yanki/core';
import { LogOut, MoreHorizontal, UserPlus } from 'lucide-react';
import { useCallback, useEffect, useState } from 'react';
import { useRetryOnReconnect } from '../../shell/PartBoundary.tsx';
import {
  useChatClient,
  useConnectionState,
  useConversation,
  useConversationName,
  usePresence,
  usePresenceInterest,
  useSelfId,
  useUserName,
} from '../../data/index.ts';
import { UserPicker } from '../../data/people/UserPicker.tsx';
import {
  announce,
  Avatar,
  Banner,
  Button,
  Dialog,
  DialogClose,
  IconButton,
  Menu,
  MenuItem,
  Spinner,
  useT,
} from '../../ui/index.ts';
import { peopleMessages } from './messages.ts';
import type { PeopleTranslate } from './messages.ts';

/** docs/protocol.md "Gruplar": the group cap (250 by default) bounds one add request too. */
const MAX_ADD = 250;

/** What failed: each refusal is told in the dialog's words (docs/protocol.md, the group routes). */
export type GroupAction = 'load' | 'add' | 'remove' | 'leave';

/**
 * The refusal of a group route in words (docs/protocol.md "`POST …/members`", "`DELETE
 * …/members/{userId}`"): `404` for the caller means the group is gone or the caller is no longer
 * in it (and for an add, a person who cannot be added), `403` a removal by someone who is not the
 * owner, `422` the group's cap, `429` the add bucket, anything else the network or the server.
 */
export function groupProblem(t: PeopleTranslate, action: GroupAction, error: unknown): string {
  if (!isYankiApiError(error) || error.reason !== 'http') return t('groupFailedNetwork');
  switch (error.status ?? 0) {
    case 404:
      return t(action === 'add' ? 'groupAddNotFound' : 'groupNotFound');
    case 403:
      return t('groupForbiddenRemove');
    case 422:
      return t('groupLimit');
    case 429:
      return t('groupRateLimited');
    default:
      return t('groupFailed');
  }
}

type Confirm =
  | { readonly kind: 'leave' }
  | { readonly kind: 'remove'; readonly userId: string; readonly name: string };

/**
 * A group conversation's details (P20 (ge)): its members with their presence as the list shows it,
 * "add people" through the directory's picker (any member may add, K9), "remove from the group"
 * for the owner, and "leave the group" with its confirmation. Renaming has no route (M4). Who may
 * do what is the server's (docs/protocol.md, the group routes): a refusal is told in words. After
 * leaving, the Chat section opens with nothing selected; the conversation leaves the list when the
 * membership hint arrives (the server gives the caller nothing more of it).
 */
export function GroupDetailsDialog({
  conversationId,
  onClose,
}: {
  readonly conversationId: string;
  readonly onClose: () => void;
}) {
  const t = useT(peopleMessages);
  const client = useChatClient();
  const navigate = useNavigate();
  const { conversationId: openId } = useParams({ strict: false });
  const self = useSelfId();
  const view = useConversation(conversationId);
  const name = useConversationName(view);
  const members = useGroupMembers(conversationId);
  const online = useConnectionState() === 'online';
  const [adding, setAdding] = useState(false);
  const [confirm, setConfirm] = useState<Confirm | null>(null);
  const list = members.list ?? [];
  const owner = list.some((member) => member.userId === self && member.role === 'owner');
  const alone = list.length === 1 && list.at(0)?.userId === self;
  usePresenceInterest(list.map((member) => member.userId).filter((id) => id !== self));

  return (
    <Dialog
      open
      onOpenChange={(next) => {
        if (!next) onClose();
      }}
      title={t('groupTitle', { name })}
      size="md"
    >
      <div className="flex flex-col gap-4">
        <div className="flex flex-wrap gap-2">
          <Button
            onClick={() => {
              setAdding(true);
            }}
          >
            <UserPlus aria-hidden className="size-(--yk-size-icon-sm)" />
            {t('groupAdd')}
          </Button>
          <Button
            variant="danger"
            onClick={() => {
              setConfirm({ kind: 'leave' });
            }}
          >
            <LogOut aria-hidden className="size-(--yk-size-icon-sm)" />
            {t('groupLeave')}
          </Button>
        </div>
        <section aria-labelledby="group-members" className="flex flex-col gap-2">
          <h3 id="group-members" className="text-md font-semibold">
            {members.list === undefined
              ? t('groupMembers')
              : t('groupMemberCount', { count: members.list.length })}
          </h3>
          {members.list === undefined ? (
            members.error === undefined ? (
              <Spinner size="sm" label={t('groupLoading')} />
            ) : (
              <Banner
                tone="danger"
                action={
                  <Button size="sm" onClick={members.reload}>
                    {t('groupRetry')}
                  </Button>
                }
              >
                {/* Read again by itself when the connection is back (P20 (gy) 5). */}
                {!online && !isHttpError(members.error)
                  ? t('groupLoadOffline')
                  : groupProblem(t, 'load', members.error)}
              </Banner>
            )
          ) : (
            <ul aria-label={t('groupMembersOf', { name })} className="flex flex-col gap-0.5">
              {members.list.map((member) => (
                <MemberRow
                  key={member.userId}
                  member={member}
                  self={member.userId === self}
                  canRemove={owner && member.userId !== self}
                  onRemove={(memberName) => {
                    setConfirm({ kind: 'remove', userId: member.userId, name: memberName });
                  }}
                />
              ))}
            </ul>
          )}
        </section>
      </div>

      <AddMembersDialog
        open={adding}
        onOpenChange={setAdding}
        exclude={new Set(list.map((member) => member.userId))}
        onAdd={async (userIds) => {
          const result = await client.addMembers(conversationId, userIds, false);
          members.reload();
          return result.added.length;
        }}
      />

      {confirm === null ? null : (
        <ConfirmStep
          title={
            confirm.kind === 'leave'
              ? t('groupLeaveTitle', { name })
              : t('groupRemoveTitle', { name: confirm.name })
          }
          description={
            confirm.kind === 'remove'
              ? t('groupRemoveBody', { name: confirm.name, group: name })
              : alone
                ? t('groupLeaveLastBody')
                : owner
                  ? t('groupLeaveOwnerBody')
                  : t('groupLeaveBody')
          }
          confirm={t(confirm.kind === 'leave' ? 'groupLeave' : 'groupRemove')}
          action={confirm.kind}
          onClose={() => {
            setConfirm(null);
          }}
          onConfirm={async () => {
            if (confirm.kind === 'remove') {
              await client.removeMember(conversationId, confirm.userId);
              announce(t('groupRemoved', { name: confirm.name }));
              members.reload();
              return;
            }
            if (self === null) return;
            await client.removeMember(conversationId, self);
            announce(t('groupLeft', { name }));
            onClose();
            // Not a member any more: its screen, when open, has nothing to show.
            if (openId === conversationId) await navigate({ to: '/chat' });
          }}
        />
      )}
    </Dialog>
  );
}

function MemberRow({
  member,
  self,
  canRemove,
  onRemove,
}: {
  readonly member: ConversationMember;
  readonly self: boolean;
  readonly canRemove: boolean;
  readonly onRemove: (name: string) => void;
}) {
  const t = useT(peopleMessages);
  const name = useUserName(member.userId);
  const online = usePresence(self ? '' : member.userId);
  return (
    <li className="flex items-center gap-3 rounded-md px-2 py-1.5 hover:bg-hover">
      <Avatar
        name={name}
        size="sm"
        {...(self || online === undefined ? {} : { presence: online ? 'online' : 'offline' })}
      />
      <span className="min-w-0 flex-1 truncate">
        {name}
        {self ? <span className="text-fg-muted"> ({t('groupYou')})</span> : null}
      </span>
      {member.role === 'owner' ? (
        <span className="text-sm text-fg-muted">{t('groupOwner')}</span>
      ) : null}
      {canRemove ? (
        <Menu
          align="end"
          trigger={
            <IconButton
              label={t('groupMemberActions', { name })}
              icon={<MoreHorizontal aria-hidden />}
              size="sm"
            />
          }
        >
          <MenuItem
            danger
            onSelect={() => {
              onRemove(name);
            }}
          >
            {t('groupRemove')}
          </MenuItem>
        </Menu>
      ) : null}
    </li>
  );
}

/** Picking people from the directory to add (members are not offered). */
function AddMembersDialog({
  open,
  onOpenChange,
  exclude,
  onAdd,
}: {
  readonly open: boolean;
  readonly onOpenChange: (open: boolean) => void;
  readonly exclude: ReadonlySet<string>;
  /** Resolves with how many were added (people already in are skipped by the server). */
  readonly onAdd: (userIds: readonly string[]) => Promise<number>;
}) {
  const t = useT(peopleMessages);
  const [selected, setSelected] = useState<readonly DirectoryUser[]>([]);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const tooMany = selected.length > MAX_ADD;

  function close(next: boolean) {
    if (!next) {
      setSelected([]);
      setError(null);
    }
    onOpenChange(next);
  }

  async function add() {
    setBusy(true);
    setError(null);
    try {
      const added = await onAdd(selected.map((user) => user.id));
      announce(t('groupAdded', { count: added }));
      close(false);
    } catch (failure) {
      const text = groupProblem(t, 'add', failure);
      setError(text);
      announce(text, 'assertive');
    } finally {
      setBusy(false);
    }
  }

  return (
    <Dialog
      open={open}
      onOpenChange={close}
      title={t('groupAddTitle')}
      description={t('groupAddBody')}
      size="md"
      footer={
        <>
          {busy ? <Spinner size="sm" label={t('groupSaving')} /> : null}
          <DialogClose>
            <Button>{t('groupCancel')}</Button>
          </DialogClose>
          <Button
            variant="primary"
            disabled={selected.length === 0 || tooMany || busy}
            onClick={() => void add()}
          >
            {t('groupAddConfirm')}
          </Button>
        </>
      }
    >
      <div className="flex flex-col gap-3">
        <UserPicker
          label={t('groupFindPeople')}
          selected={selected}
          onSelectedChange={setSelected}
          exclude={exclude}
        />
        {tooMany ? <Banner tone="warning">{t('groupLimit')}</Banner> : null}
        {error === null ? null : <Banner tone="danger">{error}</Banner>}
      </div>
    </Dialog>
  );
}

/** Leaving or removing someone, confirmed with what it does; a refusal stays in it, in words. */
function ConfirmStep({
  title,
  description,
  confirm,
  action,
  onClose,
  onConfirm,
}: {
  readonly title: string;
  readonly description: string;
  readonly confirm: string;
  readonly action: GroupAction;
  readonly onClose: () => void;
  readonly onConfirm: () => Promise<void>;
}) {
  const t = useT(peopleMessages);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  return (
    <Dialog
      open
      onOpenChange={(next) => {
        if (!next) onClose();
      }}
      title={title}
      description={description}
      footer={
        <>
          {busy ? <Spinner size="sm" label={t('groupSaving')} /> : null}
          <DialogClose>
            <Button>{t('groupCancel')}</Button>
          </DialogClose>
          <Button
            variant="danger"
            disabled={busy}
            onClick={() => {
              setBusy(true);
              setError(null);
              onConfirm().then(onClose, (failure: unknown) => {
                const text = groupProblem(t, action, failure);
                setError(text);
                announce(text, 'assertive');
                setBusy(false);
              });
            }}
          >
            {confirm}
          </Button>
        </>
      }
    >
      {error === null ? null : <Banner tone="danger">{error}</Banner>}
    </Dialog>
  );
}

/** An answer of the server, as opposed to a request that did not reach it. */
function isHttpError(error: unknown): boolean {
  return isYankiApiError(error) && error.reason === 'http';
}

/**
 * The group's members (the M2 route), read when the dialog opens, after a change, and again when
 * the connection comes back after a read that got no answer (the dialog may have opened offline).
 * A read the server refused keeps "Try again" (P20 (ha), as the member lists do).
 */
function useGroupMembers(conversationId: string) {
  const client = useChatClient();
  const [list, setList] = useState<readonly ConversationMember[] | undefined>();
  const [error, setError] = useState<unknown>(undefined);
  const [round, setRound] = useState(0);
  useEffect(() => {
    let live = true;
    client.members(conversationId).then(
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
  }, [client, conversationId, round]);
  const reload = useCallback(() => {
    setError(undefined);
    setRound((value) => value + 1);
  }, []);
  useRetryOnReconnect(() => {
    if (error !== undefined && !isHttpError(error)) reload();
  });
  return { list, error, reload };
}
