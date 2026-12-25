import { defineMessages } from '@yanki/i18n';
import { isYankiApiError } from '@yanki/core';
import type { DirectoryUser } from '@yanki/core';
import { useChatClient, useDirectoryCache } from '@yanki/hooks';
import { Check, X } from 'lucide-react';
import { useEffect, useId, useRef, useState } from 'react';
import {
  announce,
  Avatar,
  cx,
  IconButton,
  Spinner,
  TextField,
  useListNavigation,
  useT,
} from '../../ui/index.ts';
import { useM3Gate } from '../featureGate.ts';
import en from './i18n.en.ts';
import tr from './i18n.tr.ts';

const pickerMessages = defineMessages(tr, en);

/** Typing pauses this long before a directory search goes out: one request per pause. */
export const USER_SEARCH_DEBOUNCE_MS = 250;
const SEARCH_LIMIT = 20;
/** The server takes 1–100 code points after trimming. */
const MAX_QUERY_CODE_POINTS = 100;

export type UserSearch =
  | { readonly status: 'idle' }
  | { readonly status: 'searching'; readonly users: readonly DirectoryUser[] }
  | { readonly status: 'done'; readonly users: readonly DirectoryUser[] }
  | { readonly status: 'failed' | 'rate-limited'; readonly users: readonly DirectoryUser[] };

const IDLE: UserSearch = { status: 'idle' };

/**
 * The directory search (`DirectoryApi.search`, K11 (b)) with the people picker's rules: trimmed
 * and cut to what the server takes, one request per typing pause, an answer to an older query is
 * dropped, the users an answer brings go to the directory cache (their names are known everywhere
 * at once). Below feature level 3 nothing is sent (`enabled` false).
 */
export function useUserSearch(query: string, enabled: boolean): UserSearch {
  const client = useChatClient();
  const directory = useDirectoryCache();
  const wanted = Array.from(query.trim()).slice(0, MAX_QUERY_CODE_POINTS).join('');
  const [answer, setAnswer] = useState<{ query: string; result: UserSearch }>({
    query: '',
    result: IDLE,
  });

  useEffect(() => {
    if (!enabled || wanted === '') return undefined;
    let live = true;
    const timer = setTimeout(() => {
      client.directoryApi.search(wanted, SEARCH_LIMIT).then(
        (users) => {
          if (!live) return;
          directory.remember(users);
          setAnswer({ query: wanted, result: { status: 'done', users } });
        },
        (error: unknown) => {
          if (!live) return;
          const rateLimited = isYankiApiError(error) && error.status === 429;
          setAnswer((previous) => ({
            query: wanted,
            result: {
              status: rateLimited ? 'rate-limited' : 'failed',
              users: 'users' in previous.result ? previous.result.users : [],
            },
          }));
        },
      );
    }, USER_SEARCH_DEBOUNCE_MS);
    return () => {
      live = false;
      clearTimeout(timer);
    };
  }, [client, directory, wanted, enabled]);

  if (!enabled || wanted === '') return IDLE;
  if (answer.query === wanted) return answer.result;
  return { status: 'searching', users: 'users' in answer.result ? answer.result.users : [] };
}

export interface UserPickerProps {
  /** The field's label. */
  readonly label: string;
  readonly selected: readonly DirectoryUser[];
  readonly onSelectedChange: (users: readonly DirectoryUser[]) => void;
  /** One person only: choosing another replaces the choice. */
  readonly single?: boolean;
  /** Ids not offered (the caller, people already in). */
  readonly exclude?: ReadonlySet<string>;
  readonly disabled?: boolean;
  /** Help under the field instead of the default. */
  readonly hint?: string;
}

/**
 * Finds people in the directory and selects one or several (a combobox: the arrow keys move in the
 * results, Enter selects, Escape clears; the selection is listed with a remove button per person).
 * Shared by the team and channel member dialogs, the search filters and the admin panel. Inactive
 * users are not offered by the server's search.
 */
export function UserPicker({
  label,
  selected,
  onSelectedChange,
  single = false,
  exclude,
  disabled = false,
  hint,
}: UserPickerProps) {
  const t = useT(pickerMessages);
  const gate = useM3Gate();
  const available = gate === 'open';
  const [query, setQuery] = useState('');
  const [activeIndex, setActiveIndex] = useState(0);
  const search = useUserSearch(query, available && !disabled);
  const listId = useId();
  const list = useRef<HTMLUListElement>(null);
  const users =
    'users' in search ? search.users.filter((user) => exclude?.has(user.id) !== true) : [];
  // The rows of an older text (its successor's answer on its way, or failed) stay drawn, but none of
  // them is active: the keys act only on the answer to the text as it stands.
  const current = search.status === 'done';
  const rows = current ? users.length : 0;
  const active = Math.min(activeIndex, rows - 1);
  const selectedIds = new Set(selected.map((user) => user.id));
  const navigation = useListNavigation({
    count: rows,
    activeIndex: active,
    onActiveIndexChange: setActiveIndex,
    focus: 'none',
  });

  function toggle(user: DirectoryUser) {
    if (selectedIds.has(user.id)) {
      onSelectedChange(selected.filter((other) => other.id !== user.id));
      announce(t('removed', { name: user.displayName }));
    } else {
      onSelectedChange(single ? [user] : [...selected, user]);
      announce(t('added', { name: user.displayName }));
    }
  }

  return (
    <div className="flex flex-col gap-2">
      <TextField
        label={label}
        hint={gate === 'closed' ? t('unavailable') : (hint ?? t('hint'))}
        disabled={!available || disabled}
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
            // Escape clears the field first; a second Escape reaches the dialog around it.
            event.preventDefault();
            event.stopPropagation();
            setQuery('');
          }
        }}
      />
      <p role="status" className="text-sm text-fg-muted">
        {search.status === 'searching' ? (
          <Spinner size="sm" label={t('searching')} />
        ) : search.status === 'failed' ? (
          t('failed')
        ) : search.status === 'rate-limited' ? (
          t('rateLimited')
        ) : search.status === 'done' ? (
          t('resultCount', { count: users.length })
        ) : null}
      </p>
      <ul
        ref={list}
        id={listId}
        role="listbox"
        aria-label={t('results')}
        aria-multiselectable={!single}
        className="flex max-h-64 flex-col gap-0.5 overflow-y-auto"
      >
        {users.map((user, index) => (
          // Keys belong to the combobox's field (aria-activedescendant); the pointer selects here.
          // eslint-disable-next-line jsx-a11y/click-events-have-key-events
          <li
            key={user.id}
            id={navigation.itemId(index)}
            role="option"
            aria-selected={selectedIds.has(user.id)}
            className={cx(
              'flex cursor-pointer items-center gap-3 rounded-md border px-2 py-1.5',
              index === active
                ? 'border-line-strong bg-hover'
                : 'border-transparent hover:bg-hover',
            )}
            onPointerDown={(event) => {
              event.preventDefault();
            }}
            onClick={() => {
              if (current) setActiveIndex(index);
              toggle(user);
            }}
          >
            <Avatar name={user.displayName} size="sm" />
            <span className="flex min-w-0 flex-1 flex-col">
              <span className="truncate text-md">{user.displayName}</span>
              {user.upn === undefined ? null : (
                <span className="truncate text-sm text-fg-muted">{user.upn}</span>
              )}
            </span>
            <span
              className={cx(
                'flex shrink-0 [&_svg]:size-(--yk-size-icon-sm)',
                !selectedIds.has(user.id) && 'invisible',
              )}
            >
              <Check aria-hidden />
            </span>
          </li>
        ))}
      </ul>
      {selected.length === 0 ? null : (
        <ul aria-label={t('selected')} className="flex flex-wrap gap-2">
          {selected.map((user) => (
            <li
              key={user.id}
              className="flex items-center gap-2 rounded-full border border-line bg-surface py-0.5 ps-1 pe-0.5"
            >
              <Avatar name={user.displayName} size="sm" />
              <span className="text-md">
                {user.displayName}
                {user.active ? null : <span className="text-fg-muted"> ({t('inactive')})</span>}
              </span>
              <IconButton
                label={t('remove', { name: user.displayName })}
                icon={<X aria-hidden />}
                size="sm"
                onClick={() => {
                  toggle(user);
                }}
              />
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}
