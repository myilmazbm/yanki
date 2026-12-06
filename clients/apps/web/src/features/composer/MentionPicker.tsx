import { foldName } from '@yanki/core';
import type { ChatClient, DirectoryUser } from '@yanki/core';
import { sortByText } from '@yanki/i18n';
import { useEffect, useImperativeHandle, useState } from 'react';
import {
  useChatClient,
  useConversation,
  useDirectoryCache,
  useMessageLimits,
  useSelfId,
} from '../../data/index.ts';
import { cx, Spinner, useLocale, useT } from '../../ui/index.ts';
import { textMessages } from '../../text/messages.ts';
import { composerPartMessages } from './picker/messages.ts';
import type { MentionChoice, PickerProps } from './useMentionField.ts';

/** Suggestions shown at most. */
const MAX_SHOWN = 8;
/** Up to this many members, every member's name is asked for and matched on the device. */
const LOCAL_MEMBERS = 200;
/** A member list read this long ago is read again when the picker opens. */
const MEMBERS_FRESH_MS = 60_000;
/** Typing pauses this long before the directory is searched (large conversations). */
const SEARCH_DEBOUNCE_MS = 250;

interface Members {
  readonly at: number;
  readonly ids: ReadonlySet<string>;
  readonly roleOf: ReadonlyMap<string, string>;
}

/** Member lists by client and conversation, read when the picker first needs them. */
const memberLists = new WeakMap<ChatClient, Map<string, Promise<Members>>>();

function membersOf(client: ChatClient, conversationId: string): Promise<Members> {
  let lists = memberLists.get(client);
  if (lists === undefined) {
    lists = new Map();
    memberLists.set(client, lists);
  }
  const cached = lists.get(conversationId);
  if (cached !== undefined) return cached;
  const read = client.members(conversationId).then((result) => ({
    at: Date.now(),
    ids: new Set(result.members.map((member) => member.userId)),
    roleOf: new Map(result.members.map((member) => [member.userId, member.role])),
  }));
  lists.set(conversationId, read);
  read.then(
    () => {
      setTimeout(() => {
        if (lists.get(conversationId) === read) lists.delete(conversationId);
      }, MEMBERS_FRESH_MS);
    },
    () => {
      if (lists.get(conversationId) === read) lists.delete(conversationId);
    },
  );
  return read;
}

type Load =
  | { readonly state: 'loading' }
  | { readonly state: 'failed' }
  | { readonly state: 'ready'; readonly members: Members };

interface Suggestion extends MentionChoice {
  readonly detail?: string;
}

/**
 * The mention picker (loads when `@` is first typed): people of the conversation whose name or
 * UPN starts with what follows the `@` (folded as the server folds names), names from the
 * directory. Small conversations are matched on the device; large ones also search the directory
 * and keep its members. "Everyone" is offered where the writer may use it (K6): up to
 * `everyoneMaxMembers` members anyone, beyond that the owner and admins (the effective role in a
 * team channel); never in a direct conversation. The field keeps the focus and drives the list
 * from the keyboard (`aria-activedescendant`).
 */
export default function MentionPicker({
  conversationId,
  query,
  listId,
  handleRef,
  onPick,
  onActiveChange,
}: PickerProps) {
  const t = useT(composerPartMessages);
  const words = useT(textMessages);
  const locale = useLocale();
  const client = useChatClient();
  const directory = useDirectoryCache();
  const conversation = useConversation(conversationId);
  const limits = useMessageLimits();
  const self = useSelfId();
  const [load, setLoad] = useState<Load>({ state: 'loading' });
  const [found, setFound] = useState<readonly DirectoryUser[]>([]);
  const [active, setActive] = useState(0);
  // Names arrive in the directory cache; any change draws the suggestions again.
  const [, setNamesSeen] = useState(0);
  useEffect(
    () =>
      directory.onChange(() => {
        setNamesSeen((seen) => seen + 1);
      }),
    [directory],
  );

  useEffect(() => {
    let live = true;
    membersOf(client, conversationId).then(
      (members) => {
        if (!live) return;
        setLoad({ state: 'ready', members });
        if (members.ids.size <= LOCAL_MEMBERS) directory.request(members.ids);
      },
      () => {
        if (live) setLoad({ state: 'failed' });
      },
    );
    return () => {
      live = false;
    };
  }, [client, conversationId, directory]);

  const members = load.state === 'ready' ? load.members : undefined;
  const large = members !== undefined && members.ids.size > LOCAL_MEMBERS;
  const folded = foldName(query.trim());

  useEffect(() => {
    if (!large || folded === '') return undefined;
    let live = true;
    const timer = setTimeout(() => {
      client.directoryApi.search(query.trim(), 20).then(
        (users) => {
          if (!live) return;
          directory.remember(users);
          setFound(users);
        },
        () => {
          // The directory is busy or unreachable: the names already known still match.
        },
      );
    }, SEARCH_DEBOUNCE_MS);
    return () => {
      live = false;
      clearTimeout(timer);
    };
  }, [client, directory, large, folded, query]);

  const suggestions: Suggestion[] = [];
  if (members !== undefined) {
    const role = conversation?.effectiveRole ?? conversation?.role;
    const everyoneAllowed =
      conversation?.type !== undefined &&
      conversation.type !== 'dm' &&
      (members.ids.size <= limits.everyoneMaxMembers || role === 'owner' || role === 'admin');
    const everyoneName = words('everyone');
    if (everyoneAllowed && matches(folded, foldName(everyoneName.replace(/^@/, '')), undefined))
      suggestions.push({ id: 'everyone', name: everyoneName, detail: t('everyoneDetail') });
    const candidates = new Map<string, DirectoryUser>();
    const ids = large ? found.map((user) => user.id) : [...members.ids];
    for (const id of ids) {
      if (id === self || !members.ids.has(id)) continue;
      const user = directory.get(id);
      if (user === undefined || user === null) continue;
      if (matches(folded, foldName(user.displayName), user.upn)) candidates.set(id, user);
    }
    const people = sortByText([...candidates.values()], (user) => user.displayName, locale);
    for (const user of people.slice(0, MAX_SHOWN - suggestions.length)) {
      suggestions.push({
        id: user.id,
        name: user.displayName,
        ...(user.upn === undefined ? {} : { detail: user.upn }),
      });
    }
  }
  const shown = suggestions.slice(0, MAX_SHOWN);
  const current = Math.min(active, Math.max(0, shown.length - 1));
  const optionId = (index: number): string => `${listId}-${String(index)}`;
  const activeOption = shown.length === 0 ? undefined : optionId(current);

  useEffect(() => {
    onActiveChange(activeOption);
  }, [activeOption, onActiveChange]);

  useImperativeHandle(
    handleRef,
    () => ({
      count: shown.length,
      move: (delta: number) => {
        if (shown.length === 0) return;
        setActive((current + delta + shown.length) % shown.length);
      },
      pick: () => {
        const choice = shown[current];
        if (choice === undefined) return false;
        onPick({ id: choice.id, name: choice.name });
        return true;
      },
    }),
    [shown, current, onPick],
  );

  return (
    <div className="absolute inset-x-0 bottom-full mb-1 rounded-md border border-line bg-raised p-1 text-md shadow-popover">
      {load.state === 'loading' ? (
        <Spinner size="sm" label={t('mentionLoading')} className="m-2" />
      ) : load.state === 'failed' ? (
        <p role="status" className="p-2 text-sm text-fg-muted">
          {t('mentionFailed')}
        </p>
      ) : shown.length === 0 ? (
        <p role="status" className="p-2 text-sm text-fg-muted">
          {t(large && folded === '' ? 'mentionTypeName' : 'mentionNone')}
        </p>
      ) : (
        <>
          <span role="status" className="sr-only">
            {t('mentionCount', { count: shown.length })}
          </span>
          <ul id={listId} role="listbox" aria-label={t('mentionListLabel')}>
            {shown.map((suggestion, index) => (
              // The field keeps the focus and drives the options (`aria-activedescendant`); a
              // press picks.
              // eslint-disable-next-line jsx-a11y/click-events-have-key-events
              <li
                key={suggestion.id}
                id={optionId(index)}
                role="option"
                aria-selected={index === current}
                className={cx(
                  'flex cursor-default items-baseline gap-2 rounded-sm px-2 py-1',
                  index === current ? 'bg-hover' : '',
                )}
                // The field keeps the focus: a press picks without blurring it.
                onMouseDown={(event) => {
                  event.preventDefault();
                }}
                onClick={() => {
                  onPick({ id: suggestion.id, name: suggestion.name });
                }}
              >
                <span className="truncate font-semibold">{suggestion.name}</span>
                {suggestion.detail === undefined ? null : (
                  <span className="truncate text-xs text-fg-muted">{suggestion.detail}</span>
                )}
              </li>
            ))}
          </ul>
        </>
      )}
    </div>
  );
}

/** The folded name (any of its words) or the UPN starts with the folded query. */
function matches(query: string, name: string, upn: string | undefined): boolean {
  if (query === '') return true;
  if (name.startsWith(query) || name.split(' ').some((word) => word.startsWith(query))) return true;
  return upn !== undefined && foldName(upn).startsWith(query);
}
