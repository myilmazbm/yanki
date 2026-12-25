import { useNavigate } from '@tanstack/react-router';
import { isYankiApiError, uuidv7 } from '@yanki/core';
import type { ChatClient, ChatState, DirectoryUser } from '@yanki/core';
import { useChatSelector, useOptionalChatClient } from '@yanki/hooks';
import { ArrowLeft, Check, X } from 'lucide-react';
import { useCallback, useId, useRef, useState } from 'react';
import {
  useChatClient,
  useM3Gate,
  usePresence,
  usePresenceInterest,
  useSelfId,
} from '../../data/index.ts';
import { SectionLayout } from '../../shell/SectionLayout.tsx';
import {
  announce,
  Avatar,
  Banner,
  Button,
  cx,
  IconButton,
  Spinner,
  TextField,
  useListNavigation,
  useT,
} from '../../ui/index.ts';
import { peopleMessages } from './messages.ts';
import { usePeopleSearch } from './usePeopleSearch.ts';

/** `Yanki:Chat:MaxGroupTitleLength` default; the server answers 422 above its own setting. */
const MAX_GROUP_TITLE = 200;

/**
 * `/chat/new`: find people in the directory and start a conversation with them. One person opens
 * the direct conversation (the existing one when there is one: looked up here first, and the
 * server's `POST …/dm` returns the existing one too); several people and a name make a group.
 */
export function NewChatPage() {
  const t = useT(peopleMessages);
  const client = useOptionalChatClient();
  const [selected, setSelected] = useState<readonly DirectoryUser[]>([]);
  if (client === null) {
    return (
      <SectionLayout
        listLabel={t('title')}
        list={<Spinner size="sm" className="m-4" />}
        main={null}
      />
    );
  }
  return (
    <SectionLayout
      listLabel={t('title')}
      list={<Picker selected={selected} onSelectedChange={setSelected} />}
      main={<StartForm selected={selected} onSelectedChange={setSelected} />}
    />
  );
}

// The few lines below are copies, not imports: a module that this lazy page and another lazy part
// (`features/calls/meeting/unavailable/`) both imported would become a chunk of its own, one more
// request on every page (web README "İlk yük"). A test pins the copies.

/** `CALLS_LEVEL` of `features/calls/loader.tsx` (the core's `CALLS_FEATURE_LEVEL`), written out. */
export const MEETINGS_LEVEL = 5;

/**
 * `leaveMeetingLink` of `platform/meetingLink.ts`, written out with its key (`MEETING_LINK_KEY`
 * there): the first load exports nothing more for this page.
 */
export function leaveMeetingLink(href: string): void {
  sessionStorage.setItem('yanki.meet', href);
  dispatchEvent(new Event('yanki.meet'));
}

/**
 * Whether calls are announced to this connection, as the calls entry's `available` reads it: the
 * effective feature level is 5 or more and the node's `Welcome` says `callsEnabled`. `undefined`
 * while the connection is not open (its `Welcome` is not known then). Read as a store selector:
 * the store changes with every `Welcome` (its level and connection), so it is read again then.
 */
function callsAnnounced(chat: ChatClient, state: ChatState): boolean | undefined {
  const welcome = chat.ws.welcome;
  if (welcome === null) return undefined;
  return state.featureLevel >= MEETINGS_LEVEL && welcome.limits?.callsEnabled === true;
}

/**
 * "Start a meeting" (P43 a): shown only where calls are announced to this connection, as the
 * conversation header's call button is; while the connection reconnects it keeps the last answer,
 * as that button does (the calls entry keeps the last `Welcome`'s). It opens the calls chunk's
 * create form in place (the meeting link's `/meet`, left in the tab: no address changes, no request
 * is made).
 */
function StartMeeting() {
  const t = useT(peopleMessages);
  const client = useChatClient();
  // A subscription, not a plain read in render: the React Compiler keeps a plain call's first answer
  // for as long as `client` stays, and the button never came where the page opened before the
  // connection's `Welcome` (m5-web-test-compiler).
  const now = useChatSelector(
    useCallback((state: ChatState) => callsAnnounced(client, state), [client]),
  );
  const [known, setKnown] = useState(now);
  if (now !== undefined && now !== known) setKnown(now);
  if ((now ?? known) !== true) return null;
  return (
    <Button
      variant="secondary"
      data-meeting-start=""
      onClick={() => {
        leaveMeetingLink('/meet');
      }}
    >
      {t('startMeeting')}
    </Button>
  );
}

function Picker({
  selected,
  onSelectedChange,
}: {
  readonly selected: readonly DirectoryUser[];
  readonly onSelectedChange: (users: readonly DirectoryUser[]) => void;
}) {
  const t = useT(peopleMessages);
  const navigate = useNavigate();
  const self = useSelfId();
  const gate = useM3Gate();
  const available = gate === 'open';
  const [query, setQuery] = useState('');
  const [activeIndex, setActiveIndex] = useState(0);
  const search = usePeopleSearch(query, available);
  const listId = useId();
  const list = useRef<HTMLUListElement>(null);
  const users = 'users' in search ? search.users.filter((user) => user.id !== self) : [];
  usePresenceInterest(users.map((user) => user.id));
  // The rows of an older text (its successor's answer on its way, or failed) stay drawn, but none of
  // them is active: the keys act only on the answer to the text as it stands.
  const current = search.status === 'done';
  const rows = current ? users.length : 0;
  const active = Math.min(activeIndex, rows - 1);
  const selectedIds = new Set(selected.map((user) => user.id));

  function toggle(user: DirectoryUser) {
    if (selectedIds.has(user.id)) {
      onSelectedChange(selected.filter((other) => other.id !== user.id));
      announce(t('removed', { name: user.displayName }));
    } else {
      onSelectedChange([...selected, user]);
      announce(t('added', { name: user.displayName }));
    }
  }

  const navigation = useListNavigation({
    count: rows,
    activeIndex: active,
    onActiveIndexChange: setActiveIndex,
    focus: 'none',
  });

  return (
    <div className="flex h-full flex-col gap-3 p-3">
      <div className="flex items-center gap-1">
        <IconButton
          label={t('back')}
          icon={<ArrowLeft aria-hidden />}
          size="sm"
          onClick={() => {
            void navigate({ to: '/chat' });
          }}
        />
        <h1 className="min-w-0 flex-1 truncate text-lg font-semibold">{t('title')}</h1>
      </div>
      <StartMeeting />
      <TextField
        label={t('searchLabel')}
        hint={gate === 'closed' ? t('unavailable') : t('searchHint')}
        disabled={!available}
        value={query}
        role="combobox"
        aria-expanded={users.length > 0}
        aria-controls={listId}
        aria-autocomplete="list"
        {...(rows === 0 ? {} : { 'aria-activedescendant': navigation.itemId(active) })}
        autoComplete="off"
        spellCheck={false}
        onChange={(event) => {
          setQuery(event.currentTarget.value);
          setActiveIndex(0);
          if (list.current !== null) list.current.scrollTop = 0;
        }}
        onKeyDown={(event) => {
          navigation.onKeyDown(event);
          if (event.key === 'Enter' && !event.defaultPrevented) {
            const user = rows === 0 ? undefined : users[active];
            // An empty field has nothing to wait for: its Enter is the form's around it.
            if (user !== undefined || (!current && search.status !== 'idle'))
              event.preventDefault();
            if (user !== undefined) toggle(user);
          } else if (event.key === 'Escape' && query !== '') {
            event.preventDefault();
            setQuery('');
          }
        }}
      />
      <p role="status" className="text-sm text-fg-muted">
        {search.status === 'searching' ? (
          <Spinner size="sm" label={t('searching')} />
        ) : search.status === 'failed' ? (
          t('searchFailed')
        ) : search.status === 'rate-limited' ? (
          t('searchRateLimited')
        ) : search.status === 'done' ? (
          t('resultCount', { count: users.length })
        ) : null}
      </p>
      <ul
        ref={list}
        id={listId}
        role="listbox"
        aria-label={t('results')}
        aria-multiselectable
        className="flex min-h-0 flex-1 flex-col gap-0.5 overflow-y-auto"
      >
        {users.map((user, index) => (
          <PersonOption
            key={user.id}
            user={user}
            id={navigation.itemId(index)}
            active={index === active}
            selected={selectedIds.has(user.id)}
            onToggle={() => {
              if (current) setActiveIndex(index);
              toggle(user);
            }}
          />
        ))}
      </ul>
    </div>
  );
}

function PersonOption({
  user,
  id,
  active,
  selected,
  onToggle,
}: {
  readonly user: DirectoryUser;
  readonly id: string;
  readonly active: boolean;
  readonly selected: boolean;
  readonly onToggle: () => void;
}) {
  const t = useT(peopleMessages);
  const online = usePresence(user.id);
  return (
    // Keys belong to the combobox's field (aria-activedescendant); the pointer toggles here.
    // eslint-disable-next-line jsx-a11y/click-events-have-key-events
    <li
      id={id}
      role="option"
      aria-selected={selected}
      className={cx(
        'flex cursor-pointer items-center gap-3 rounded-md border px-2 py-1.5',
        active ? 'border-line-strong bg-hover' : 'border-transparent hover:bg-hover',
      )}
      onPointerDown={(event) => {
        // The field keeps the focus (combobox).
        event.preventDefault();
      }}
      onClick={onToggle}
    >
      <Avatar
        name={user.displayName}
        size="sm"
        {...(online === undefined
          ? {}
          : { presence: online ? ('online' as const) : ('offline' as const) })}
      />
      <span className="flex min-w-0 flex-1 flex-col">
        <span className="truncate text-md">{user.displayName}</span>
        {user.upn === undefined ? null : (
          <span className="truncate text-sm text-fg-muted">{user.upn}</span>
        )}
      </span>
      {online === undefined ? null : (
        <span className="sr-only">{t(online ? 'online' : 'offline')}</span>
      )}
      <span
        className={cx('flex shrink-0 [&_svg]:size-(--yk-size-icon-sm)', !selected && 'invisible')}
      >
        <Check aria-hidden />
      </span>
    </li>
  );
}

const allConversations = (state: ChatState) => state.conversations;

function StartForm({
  selected,
  onSelectedChange,
}: {
  readonly selected: readonly DirectoryUser[];
  readonly onSelectedChange: (users: readonly DirectoryUser[]) => void;
}) {
  const t = useT(peopleMessages);
  const client = useChatClient();
  const navigate = useNavigate();
  const conversations = useChatSelector(allConversations);
  const [title, setTitle] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  // One idempotency key per group being created: a retry after a lost answer returns the group
  // the first attempt made instead of a second one. A new selection or name is a new group.
  const groupKey = useRef<{ readonly signature: string; readonly requestId: string } | null>(null);
  const group = selected.length > 1;
  const trimmed = title.trim();
  const titleTooLong = Array.from(trimmed).length > MAX_GROUP_TITLE;
  const canStart = selected.length > 0 && !busy && (!group || (trimmed !== '' && !titleTooLong));

  function errorText(failure: unknown): string {
    if (isYankiApiError(failure)) {
      if (failure.status === 429) return t('startRateLimited');
      // 422 is the group name's or the group size's limit; the answer does not say which.
      if (failure.status === 422) return t('startOverLimit');
      if (failure.status === 404) return t('startNotFound');
    }
    return t('startFailed');
  }

  async function start() {
    if (!canStart) return;
    setBusy(true);
    setError(null);
    try {
      let conversationId: string;
      const [only] = selected;
      if (!group && only !== undefined) {
        const existing = conversations.find(
          (view) => view.type === 'dm' && view.dmPeerId === only.id,
        );
        conversationId = existing?.id ?? (await client.createDm(only.id)).conversation.id;
      } else {
        const memberIds = selected.map((user) => user.id);
        const signature = `${memberIds.join(',')}\n${trimmed}`;
        if (groupKey.current?.signature !== signature) {
          groupKey.current = { signature, requestId: uuidv7() };
        }
        const created = await client.createGroup(memberIds, trimmed, groupKey.current.requestId);
        conversationId = created.conversation.id;
      }
      await navigate({ to: '/chat/$conversationId', params: { conversationId } });
    } catch (failure) {
      setError(errorText(failure));
      setBusy(false);
    }
  }

  return (
    <form
      className="flex max-w-(--yk-layout-dialog-md) flex-col gap-4 p-6"
      onSubmit={(event) => {
        event.preventDefault();
        void start();
      }}
    >
      <h2 className="text-lg font-semibold">{t('selected')}</h2>
      {selected.length === 0 ? (
        <p className="text-md text-fg-muted">{t('nobodySelected')}</p>
      ) : (
        <ul aria-label={t('selected')} className="flex flex-wrap gap-2">
          {selected.map((user) => (
            <li
              key={user.id}
              className="flex items-center gap-2 rounded-full border border-line bg-surface py-0.5 ps-1 pe-0.5"
            >
              <Avatar name={user.displayName} size="sm" />
              <span className="text-md">{user.displayName}</span>
              <IconButton
                label={t('remove', { name: user.displayName })}
                icon={<X aria-hidden />}
                size="sm"
                onClick={() => {
                  onSelectedChange(selected.filter((other) => other.id !== user.id));
                  announce(t('removed', { name: user.displayName }));
                }}
              />
            </li>
          ))}
        </ul>
      )}
      {group ? (
        <TextField
          label={t('groupName')}
          hint={t('groupNameHint')}
          value={title}
          required
          {...(titleTooLong ? { error: t('groupNameTooLong', { max: MAX_GROUP_TITLE }) } : {})}
          onChange={(event) => {
            setTitle(event.currentTarget.value);
          }}
        />
      ) : null}
      {error === null ? null : <Banner tone="danger">{error}</Banner>}
      <div className="flex items-center gap-3">
        <Button type="submit" variant="primary" disabled={!canStart}>
          {group ? t('createGroup') : t('startChat')}
        </Button>
        {busy ? <Spinner size="sm" label={t('starting')} /> : null}
      </div>
    </form>
  );
}
