import { useNavigate } from '@tanstack/react-router';
import { uuidv7 } from '@yanki/core';
import type {
  Channel,
  ChannelVisibility,
  ChatState,
  DirectoryUser,
  Team,
  TeamView,
} from '@yanki/core';
import { useId, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { useChatClient, useChatSelector } from '../../data/index.ts';
import { UserPicker } from '../../data/people/UserPicker.tsx';
import {
  announce,
  Banner,
  Button,
  Dialog,
  DialogClose,
  Spinner,
  TextField,
  useT,
} from '../../ui/index.ts';
import { RadioGroup } from '../../ui/RadioGroup.tsx';
import { teamsMessages } from './messages.ts';
import { problemText } from './problems.ts';
import type { TeamAction } from './problems.ts';
import { sameNamedChannel, sameNamedTeams } from './rules.ts';
import {
  NameCheckFailed,
  otherNamesake,
  readTeamChannels,
  SameNamedChannelBanner,
  useChannelName,
  useKnownChannels,
} from './sameName.tsx';

const teamsOf = (state: ChatState): readonly TeamView[] => state.teams;

/** docs/protocol.md "Sınırlar ve hız (M3)": team name 100, description and topic 1,000 code points. */
export const MAX_TEAM_NAME = 100;
export const MAX_DESCRIPTION = 1000;
// A channel title's limit is `Yanki:Chat:MaxGroupTitleLength` (200 by default, up to 1,000) and is
// not announced to the client: the server's 422 says when a title is too long.
/** People per add request after de-duplication. */
export const MAX_ADD = 250;

function codePoints(text: string): number {
  return Array.from(text).length;
}

/** A dialog's submit with its busy state and the refusal told in the screen's words. */
function useSubmit(action: TeamAction) {
  const t = useT(teamsMessages);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  async function run(work: () => Promise<void>): Promise<boolean> {
    setBusy(true);
    setError(null);
    try {
      await work();
      return true;
    } catch (failure) {
      const text =
        failure instanceof NameCheckFailed ? t('nameCheckFailed') : problemText(t, action, failure);
      setError(text);
      announce(text, 'assertive');
      return false;
    } finally {
      setBusy(false);
    }
  }
  return {
    busy,
    error,
    run,
    reset: () => {
      setError(null);
    },
  };
}

function Footer({
  busy,
  submit,
  busyLabel,
}: {
  busy: boolean;
  submit: ReactNode;
  busyLabel: string;
}) {
  const t = useT(teamsMessages);
  return (
    <>
      {busy ? <Spinner size="sm" label={busyLabel} /> : null}
      <DialogClose>
        <Button>{t('cancel')}</Button>
      </DialogClose>
      {submit}
    </>
  );
}

/** Creating a team (K4 (a): anyone, unless the server restricts it to administrators). */
export function CreateTeamDialog({
  open,
  onOpenChange,
}: {
  readonly open: boolean;
  readonly onOpenChange: (open: boolean) => void;
}) {
  const t = useT(teamsMessages);
  const client = useChatClient();
  const navigate = useNavigate();
  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const submit = useSubmit('createTeam');
  // One idempotency key per team being created: a retry after a lost answer returns the same team.
  const key = useRef<{ signature: string; requestId: string } | null>(null);
  const trimmed = name.trim();
  const nameTooLong = codePoints(trimmed) > MAX_TEAM_NAME;
  const descriptionTooLong = codePoints(description.trim()) > MAX_DESCRIPTION;
  const valid = trimmed !== '' && !nameTooLong && !descriptionTooLong;
  // A team of the caller with the same name: a note, not a block (P20 (au), (fz)).
  const teams = useChatSelector(teamsOf);
  const namesakes = sameNamedTeams(
    trimmed,
    teams.map((view) => view.team),
  );

  function close(next: boolean) {
    if (!next) {
      setName('');
      setDescription('');
      submit.reset();
      key.current = null;
    }
    onOpenChange(next);
  }

  return (
    <Dialog
      open={open}
      onOpenChange={close}
      title={t('createTeamTitle')}
      description={t('createTeamDescription')}
      size="md"
      footer={
        <Footer
          busy={submit.busy}
          busyLabel={t('saving')}
          submit={
            <Button
              type="submit"
              form="create-team"
              variant="primary"
              disabled={!valid || submit.busy}
            >
              {t('create')}
            </Button>
          }
        />
      }
    >
      <form
        id="create-team"
        className="flex flex-col gap-3"
        onSubmit={(event) => {
          event.preventDefault();
          if (!valid) return;
          const signature = `${trimmed}\n${description.trim()}`;
          if (key.current?.signature !== signature)
            key.current = { signature, requestId: uuidv7() };
          const requestId = key.current.requestId;
          void submit.run(async () => {
            const created = await client.createTeam(
              trimmed,
              description.trim() === '' ? undefined : description.trim(),
              requestId,
            );
            announce(t('teamCreated', { name: created.team.name }));
            close(false);
            await navigate({ to: '/teams/$teamId', params: { teamId: created.team.id } });
          });
        }}
      >
        <TextField
          label={t('teamName')}
          value={name}
          required
          {...(nameTooLong ? { error: t('tooLong', { max: MAX_TEAM_NAME }) } : {})}
          onChange={(event) => {
            setName(event.currentTarget.value);
          }}
        />
        {namesakes.length === 0 ? null : <SameNamedTeams teams={namesakes} />}
        <TextArea
          label={t('teamDescription')}
          value={description}
          max={MAX_DESCRIPTION}
          onChange={setDescription}
        />
        {submit.error === null ? null : <Banner tone="danger">{submit.error}</Banner>}
      </form>
    </Dialog>
  );
}

/**
 * The caller already has a team with the typed name: what the client holds to tell them apart (the
 * caller's role and the description; the owner is not in the store and is not asked for).
 */
function SameNamedTeams({ teams }: { readonly teams: readonly Team[] }) {
  const t = useT(teamsMessages);
  const first = teams.at(0);
  if (first === undefined) return null;
  return (
    <div role="status" className="flex flex-col gap-1 text-sm text-fg-muted">
      <p>{t('teamExists', { name: first.name, count: teams.length })}</p>
      <ul className="list-disc ps-5">
        {teams.map((team) => (
          <li key={team.id}>
            {t(team.role === 'owner' ? 'roleOwner' : 'roleMember')}
            {' · '}
            {team.description ?? t('teamNoDescription')}
          </li>
        ))}
      </ul>
      <p>{t('teamExistsHint')}</p>
    </div>
  );
}

/** The team's name and description: the team owner only. An empty description removes it. */
export function EditTeamDialog({
  team,
  open,
  onOpenChange,
}: {
  readonly team: Team;
  readonly open: boolean;
  readonly onOpenChange: (open: boolean) => void;
}) {
  const t = useT(teamsMessages);
  const client = useChatClient();
  const [name, setName] = useState(team.name);
  const [description, setDescription] = useState(team.description ?? '');
  const submit = useSubmit('editTeam');
  const trimmed = name.trim();
  const nameTooLong = codePoints(trimmed) > MAX_TEAM_NAME;
  const descriptionTooLong = codePoints(description.trim()) > MAX_DESCRIPTION;
  const valid = trimmed !== '' && !nameTooLong && !descriptionTooLong;

  return (
    <Dialog
      open={open}
      onOpenChange={(next) => {
        if (next) {
          setName(team.name);
          setDescription(team.description ?? '');
          submit.reset();
        }
        onOpenChange(next);
      }}
      title={t('editTeamTitle')}
      size="md"
      footer={
        <Footer
          busy={submit.busy}
          busyLabel={t('saving')}
          submit={
            <Button
              type="submit"
              form="edit-team"
              variant="primary"
              disabled={!valid || submit.busy}
            >
              {t('save')}
            </Button>
          }
        />
      }
    >
      <form
        id="edit-team"
        className="flex flex-col gap-3"
        onSubmit={(event) => {
          event.preventDefault();
          if (!valid) return;
          void submit.run(async () => {
            await client.teamsApi.update(team.id, {
              ...(trimmed === team.name ? {} : { name: trimmed }),
              ...(description.trim() === (team.description ?? '')
                ? {}
                : { description: description.trim() }),
            });
            await client.refreshTeams();
            announce(t('saved'));
            onOpenChange(false);
          });
        }}
      >
        <TextField
          label={t('teamName')}
          value={name}
          required
          {...(nameTooLong ? { error: t('tooLong', { max: MAX_TEAM_NAME }) } : {})}
          onChange={(event) => {
            setName(event.currentTarget.value);
          }}
        />
        <TextArea
          label={t('teamDescription')}
          value={description}
          max={MAX_DESCRIPTION}
          onChange={setDescription}
        />
        {submit.error === null ? null : <Banner tone="danger">{submit.error}</Banner>}
      </form>
    </Dialog>
  );
}

/** A channel created while another of the same name came to be: told to its creator in place. */
interface CreatedNamesake {
  readonly id: string;
  readonly name: string;
  readonly other: Channel;
}

/**
 * A new channel of a team (any team member): public or private; the creator owns it. A channel the
 * team already shows under the same name (folded) is offered instead and no second one is made
 * (P20 (fz), (gy) 1): while typing against what the client knows (`known` is the team page's
 * list, joined with the channels of the tree), and on submit against the team's list read again
 * then; a failed read creates nothing. When the list read after the create shows another channel
 * of the same name (made by someone else meanwhile), the dialog stays and says so, with the way to
 * that one; both creators of such a pair are told (which came first is not known).
 */
export function CreateChannelDialog({
  team,
  known,
  open,
  onOpenChange,
}: {
  readonly team: Team;
  readonly known: readonly Channel[];
  readonly open: boolean;
  readonly onOpenChange: (open: boolean) => void;
}) {
  const t = useT(teamsMessages);
  const client = useChatClient();
  const navigate = useNavigate();
  const shownName = useChannelName();
  const teamId = team.id;
  const [title, setTitle] = useState('');
  const [topic, setTopic] = useState('');
  const [visibility, setVisibility] = useState<ChannelVisibility>('public');
  /** The team's list as the last submit read it (newer than the page's). */
  const [fresh, setFresh] = useState<readonly Channel[]>([]);
  const [namesake, setNamesake] = useState<CreatedNamesake | null>(null);
  const submit = useSubmit('createChannel');
  const key = useRef<{ signature: string; requestId: string } | null>(null);
  const trimmed = title.trim();
  const topicTooLong = codePoints(topic.trim()) > MAX_DESCRIPTION;
  const channels = useKnownChannels(teamId, [fresh, known]);
  const existing = sameNamedChannel(trimmed, channels, t('general'));
  const valid = trimmed !== '' && !topicTooLong && existing === undefined && namesake === null;

  function close(next: boolean) {
    if (!next) {
      setTitle('');
      setTopic('');
      setVisibility('public');
      setFresh([]);
      setNamesake(null);
      submit.reset();
      key.current = null;
    }
    onOpenChange(next);
  }

  async function openChannel(id: string): Promise<void> {
    close(false);
    await navigate({ to: '/teams/channel/$conversationId', params: { conversationId: id } });
  }

  async function create(): Promise<void> {
    const signature = `${trimmed}\n${topic.trim()}\n${visibility}`;
    if (key.current?.signature !== signature) key.current = { signature, requestId: uuidv7() };
    const requestId = key.current.requestId;
    // The page's list may be a minute old: the team's list is read again before anything is made.
    const before = await readTeamChannels(client, teamId);
    const found = sameNamedChannel(trimmed, before, t('general'));
    if (found !== undefined) {
      setFresh(before);
      announce(t('channelExists', { name: shownName(found) }), 'assertive');
      return;
    }
    const created = await client.createChannel(
      teamId,
      {
        title: trimmed,
        visibility,
        ...(topic.trim() === '' ? {} : { topic: topic.trim() }),
      },
      requestId,
    );
    const id = created.conversation.id;
    // Someone else may have made the same name between the read and the create: read once more.
    // A failure here only skips the notice (the channel is made).
    const after = await readTeamChannels(client, teamId).catch(() => []);
    const other = otherNamesake(id, trimmed, after, t('general'));
    if (other !== undefined) {
      setFresh(after);
      setNamesake({ id, name: trimmed, other });
      announce(t('channelCreatedNamesake', { name: trimmed }), 'assertive');
      return;
    }
    announce(t('channelCreated', { name: trimmed }));
    await openChannel(id);
  }

  return (
    <Dialog
      open={open}
      onOpenChange={close}
      title={t('createChannelTitle')}
      size="md"
      footer={
        namesake === null ? (
          <Footer
            busy={submit.busy}
            busyLabel={t('saving')}
            submit={
              <Button
                type="submit"
                form="create-channel"
                variant="primary"
                disabled={!valid || submit.busy}
              >
                {t('create')}
              </Button>
            }
          />
        ) : (
          <>
            <DialogClose>
              <Button>{t('close')}</Button>
            </DialogClose>
            <Button variant="primary" onClick={() => void openChannel(namesake.id)}>
              {t('openNewChannel')}
            </Button>
          </>
        )
      }
    >
      {namesake === null ? (
        <form
          id="create-channel"
          className="flex flex-col gap-3"
          onSubmit={(event) => {
            event.preventDefault();
            // A same-named channel is offered instead; nothing is created (Enter included).
            if (!valid || submit.busy) return;
            void submit.run(create);
          }}
        >
          <TextField
            label={t('channelName')}
            value={title}
            required
            onChange={(event) => {
              setTitle(event.currentTarget.value);
            }}
          />
          {existing === undefined ? null : (
            <SameNamedChannelBanner
              team={team}
              channel={existing}
              text={t('channelExists', { name: shownName(existing) })}
              onLeave={() => {
                close(false);
              }}
            />
          )}
          <TextArea
            label={t('channelTopic')}
            value={topic}
            max={MAX_DESCRIPTION}
            onChange={setTopic}
          />
          <RadioGroup
            legend={t('visibility')}
            value={visibility}
            onValueChange={setVisibility}
            options={[
              { value: 'public', label: t('public'), description: t('publicHint') },
              { value: 'private', label: t('private'), description: t('privateHint') },
            ]}
          />
          {submit.error === null ? null : <Banner tone="danger">{submit.error}</Banner>}
        </form>
      ) : (
        <SameNamedChannelBanner
          team={team}
          channel={namesake.other}
          text={t('channelCreatedNamesake', { name: namesake.name })}
          onLeave={() => {
            close(false);
          }}
        />
      )}
    </Dialog>
  );
}

/**
 * Adding people to a team or a channel: picked from the directory (a channel takes team members
 * only; the server answers 404 for anyone else, told as such).
 */
export function AddPeopleDialog({
  title,
  description,
  action,
  exclude,
  open,
  onOpenChange,
  onAdd,
}: {
  readonly title: string;
  readonly description: string;
  readonly action: 'addTeamMembers' | 'addChannelMembers';
  readonly exclude: ReadonlySet<string>;
  readonly open: boolean;
  readonly onOpenChange: (open: boolean) => void;
  /** Resolves with how many were added (people already in are skipped by the server). */
  readonly onAdd: (userIds: readonly string[]) => Promise<number>;
}) {
  const t = useT(teamsMessages);
  const [selected, setSelected] = useState<readonly DirectoryUser[]>([]);
  const submit = useSubmit(action);
  const tooMany = selected.length > MAX_ADD;

  function close(next: boolean) {
    if (!next) {
      setSelected([]);
      submit.reset();
    }
    onOpenChange(next);
  }

  return (
    <Dialog
      open={open}
      onOpenChange={close}
      title={title}
      description={description}
      size="md"
      footer={
        <Footer
          busy={submit.busy}
          busyLabel={t('saving')}
          submit={
            <Button
              variant="primary"
              disabled={selected.length === 0 || tooMany || submit.busy}
              onClick={() => {
                void submit.run(async () => {
                  const added = await onAdd(selected.map((user) => user.id));
                  announce(t('peopleAdded', { count: added }));
                  close(false);
                });
              }}
            >
              {t('add')}
            </Button>
          }
        />
      }
    >
      <div className="flex flex-col gap-3">
        <UserPicker
          label={t('findPeople')}
          selected={selected}
          onSelectedChange={setSelected}
          exclude={exclude}
        />
        {tooMany ? <Banner tone="warning">{t('tooManyPeople', { max: MAX_ADD })}</Banner> : null}
        {submit.error === null ? null : <Banner tone="danger">{submit.error}</Banner>}
      </div>
    </Dialog>
  );
}

/** A destructive or consequential step, confirmed with what it will do. */
export function ConfirmDialog({
  open,
  onOpenChange,
  title,
  description,
  confirm,
  danger = true,
  action,
  onConfirm,
}: {
  readonly open: boolean;
  readonly onOpenChange: (open: boolean) => void;
  readonly title: string;
  /** What will happen, in full. */
  readonly description: string;
  readonly confirm: string;
  readonly danger?: boolean;
  readonly action: TeamAction;
  readonly onConfirm: () => Promise<void>;
}) {
  const t = useT(teamsMessages);
  const submit = useSubmit(action);
  return (
    <Dialog
      open={open}
      onOpenChange={(next) => {
        if (!next) submit.reset();
        onOpenChange(next);
      }}
      title={title}
      description={description}
      footer={
        <Footer
          busy={submit.busy}
          busyLabel={t('saving')}
          submit={
            <Button
              variant={danger ? 'danger' : 'primary'}
              disabled={submit.busy}
              onClick={() => {
                void submit.run(async () => {
                  await onConfirm();
                  onOpenChange(false);
                });
              }}
            >
              {confirm}
            </Button>
          }
        />
      }
    >
      {submit.error === null ? null : <Banner tone="danger">{submit.error}</Banner>}
    </Dialog>
  );
}

/** A labelled multi-line field (description, topic) with its length rule. */
export function TextArea({
  label,
  value,
  max,
  onChange,
}: {
  readonly label: string;
  readonly value: string;
  readonly max: number;
  readonly onChange: (value: string) => void;
}) {
  const t = useT(teamsMessages);
  const tooLong = codePoints(value.trim()) > max;
  const id = useId();
  return (
    <div className="flex flex-col gap-1">
      <label htmlFor={id} className="text-sm font-semibold text-fg">
        {label}
      </label>
      <textarea
        id={id}
        value={value}
        rows={3}
        aria-invalid={tooLong ? true : undefined}
        {...(tooLong ? { 'aria-describedby': `${id}-error` } : {})}
        className="w-full min-w-0 rounded-md border border-line-strong bg-surface px-2 py-1.5 text-md text-fg aria-invalid:border-danger"
        onChange={(event) => {
          onChange(event.currentTarget.value);
        }}
      />
      {tooLong ? (
        <p id={`${id}-error`} className="text-sm text-danger-fg">
          {t('tooLong', { max })}
        </p>
      ) : null}
    </div>
  );
}
