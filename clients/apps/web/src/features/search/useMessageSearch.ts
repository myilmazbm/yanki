import { foldName, isYankiApiError, parseSearchInput } from '@yanki/core';
import type {
  ChatClient,
  ConversationView,
  DirectoryUser,
  SearchFilterName,
  SearchQuery,
  SearchResult,
} from '@yanki/core';
import { normalizeId } from '@yanki/hooks';
import type { DirectoryCache } from '@yanki/hooks';
import { useCallback, useEffect, useRef, useState } from 'react';
import { mergeQuery } from './query.ts';
import type { LocalRefusal, SearchControls } from './query.ts';

/** Typing pauses this long before a search goes out: one request per pause, never per key. */
export const SEARCH_DEBOUNCE_MS = 400;
/** The server's page (`limit` 1–50). */
export const SEARCH_PAGE = 20;

const UUID = /^[\da-f]{8}-[\da-f]{4}-[\da-f]{4}-[\da-f]{4}-[\da-f]{12}$/i;

/** The screen's states that are not results each have their own calm text. */
export type SearchStatus =
  | { readonly kind: 'idle' }
  | { readonly kind: 'refused'; readonly reason: LocalRefusal }
  | { readonly kind: 'loading' }
  | {
      readonly kind: 'results';
      readonly results: readonly SearchResult[];
      readonly hasMore: boolean;
      readonly more: 'idle' | 'loading' | 'failed';
      /** The failure of the last next-page read. */
      readonly moreError?: unknown;
    }
  | { readonly kind: 'failed'; readonly error: unknown };

export interface MessageSearch {
  readonly status: SearchStatus;
  /** Typed filters that could not be read or named nobody (left out of the request). */
  readonly unresolved: readonly { filter: SearchFilterName; value: string }[];
  /** Run now (Enter), without waiting for the typing pause. */
  readonly submit: () => void;
  /** The next page by the cursor. */
  readonly loadMore: () => void;
  /** The same query again from its first page. */
  readonly retry: () => void;
}

interface Resolvers {
  readonly client: ChatClient;
  readonly directory: DirectoryCache;
  /** The conversation's shown name (`useConversationTitler`): its own and with its team's. */
  readonly name: (
    view: ConversationView,
    peerName: string,
  ) => { readonly name: string; readonly full: string };
  readonly unknownPeer: string;
}

/**
 * The search screen's requests (docs/protocol.md "Arama (M3, T10)"): what is typed and the controls
 * become one request after a typing pause ({@link SEARCH_DEBOUNCE_MS}) or on Enter; the core's
 * parser reads the typed filters (names through the directory and the local conversation list);
 * a query the server would refuse for its length, term count or sender count is told without a
 * request. An answer to an older query is dropped. Pages follow by the cursor, in the server's
 * order (newest first).
 */
export function useMessageSearch(
  text: string,
  controls: SearchControls,
  enabled: boolean,
  resolvers: Resolvers,
): MessageSearch {
  const [status, setStatus] = useState<SearchStatus>({ kind: 'idle' });
  const [unresolved, setUnresolved] = useState<MessageSearch['unresolved']>([]);
  const generation = useRef(0);
  const current = useRef<{ query: SearchQuery; cursor: string | undefined } | null>(null);
  const resolversRef = useRef(resolvers);
  useEffect(() => {
    resolversRef.current = resolvers;
  });
  const [round, setRound] = useState(0);
  /** The next run skips the typing pause (Enter, retry). */
  const immediate = useRef(false);
  const controlsKey = JSON.stringify(controls);

  const run = useCallback(async (input: string, filters: SearchControls) => {
    const mine = ++generation.current;
    const { client } = resolversRef.current;
    let parsed: Awaited<ReturnType<typeof parseSearchInput>>;
    try {
      parsed = await parseSearchInput(input, makeResolvers(resolversRef.current), Date.now());
    } catch (error) {
      if (mine === generation.current) setStatus({ kind: 'failed', error });
      return;
    }
    if (mine !== generation.current) return;
    setUnresolved(parsed.unresolved);
    const merged = mergeQuery(parsed.query, filters);
    if ('refusal' in merged) {
      current.current = null;
      setStatus(
        merged.refusal === 'empty' ? { kind: 'idle' } : { kind: 'refused', reason: merged.refusal },
      );
      return;
    }
    current.current = { query: merged.query, cursor: undefined };
    setStatus({ kind: 'loading' });
    try {
      const page = await client.searchApi.search({ ...merged.query, limit: SEARCH_PAGE });
      if (mine !== generation.current) return;
      current.current = { query: merged.query, cursor: page.nextCursor };
      setStatus({
        kind: 'results',
        results: page.results,
        hasMore: page.nextCursor !== undefined,
        more: 'idle',
      });
    } catch (error) {
      if (mine !== generation.current) return;
      setStatus({ kind: 'failed', error });
    }
  }, []);

  // The typing pause: every change of the text or the controls restarts it.
  useEffect(() => {
    if (!enabled) return undefined;
    const filters = JSON.parse(controlsKey) as SearchControls;
    const delay = immediate.current ? 0 : SEARCH_DEBOUNCE_MS;
    immediate.current = false;
    const timer = setTimeout(() => {
      void run(text, filters);
    }, delay);
    return () => {
      clearTimeout(timer);
      // A result of the query being replaced is never shown.
      generation.current += 1;
    };
  }, [text, controlsKey, enabled, run, round]);

  const loadMore = useCallback(() => {
    const page = current.current;
    if (page?.cursor === undefined) return;
    const mine = generation.current;
    setStatus((previous) =>
      previous.kind === 'results' ? { ...previous, more: 'loading' } : previous,
    );
    const { client } = resolversRef.current;
    client.searchApi.search({ ...page.query, limit: SEARCH_PAGE, cursor: page.cursor }).then(
      (next) => {
        if (mine !== generation.current) return;
        current.current = { query: page.query, cursor: next.nextCursor };
        setStatus((previous) =>
          previous.kind === 'results'
            ? {
                kind: 'results',
                results: [...previous.results, ...next.results],
                hasMore: next.nextCursor !== undefined,
                more: 'idle',
              }
            : previous,
        );
      },
      (error: unknown) => {
        if (mine !== generation.current) return;
        setStatus((previous) =>
          previous.kind === 'results'
            ? { ...previous, more: 'failed', moreError: error }
            : previous,
        );
      },
    );
  }, []);

  function again() {
    immediate.current = true;
    setRound((value) => value + 1);
  }

  return {
    status: enabled ? status : { kind: 'idle' },
    unresolved,
    submit: again,
    loadMore,
    retry: again,
  };
}

/**
 * Names to ids for the typed filters. `from:`: an id as is; otherwise the directory's people whose
 * name or user name equals the value (folded), or the only one it finds; an ambiguous name is left
 * unresolved (the person control picks exactly). `in:`: a conversation of the list by its shown
 * name ({@link matchConversation}).
 */
function makeResolvers({ client, directory, name, unknownPeer }: Resolvers) {
  return {
    user: async (value: string): Promise<readonly string[]> => {
      if (UUID.test(value)) return [value];
      let users: readonly DirectoryUser[];
      try {
        users = await client.directoryApi.search(value, 20);
      } catch {
        // The directory did not answer: the filter is reported as not understood.
        return [];
      }
      directory.remember(users);
      const folded = foldName(value);
      const exact = users.filter(
        (user) =>
          foldName(user.displayName) === folded ||
          (user.upn !== undefined &&
            (foldName(user.upn) === folded ||
              foldName(user.upn.split('@').at(0) ?? '') === folded)),
      );
      if (exact.length > 0) return exact.map((user) => user.id);
      const [only] = users;
      return users.length === 1 && only !== undefined ? [only.id] : [];
    },
    conversation: (value: string): Promise<string | undefined> => {
      const conversations = client.store.getState().conversations;
      if (UUID.test(value)) {
        const known = conversations.find((view) => view.id === normalizeId(value));
        return Promise.resolve(known?.id);
      }
      return Promise.resolve(
        matchConversation(
          value,
          conversations.map((view) => ({
            id: view.id,
            ...name(
              view,
              view.dmPeerId === undefined
                ? unknownPeer
                : (directory.get(view.dmPeerId)?.displayName ?? unknownPeer),
            ),
          })),
        ),
      );
    },
  };
}

/** Folded for `in:`: the separator of a channel's team and every run of white space are one space. */
function foldForIn(text: string): string {
  return foldName(text)
    .replace(/[\s·]+/gu, ' ')
    .trim();
}

/**
 * The conversation an `in:` value names (P20 (fz)): by its own name or by its name with its team's
 * ("Genel" and "Genel · Operasyon", the separator typed or not), folded; an exact match of
 * exactly one conversation, else the only one either form starts with. Two teams' "General" are
 * told apart by the team only: the bare name alone names neither.
 */
export function matchConversation(
  value: string,
  conversations: readonly { readonly id: string; readonly name: string; readonly full: string }[],
): string | undefined {
  const folded = foldForIn(value);
  if (folded === '') return undefined;
  const named = conversations.map((entry) => ({
    id: entry.id,
    forms: [foldForIn(entry.name), foldForIn(entry.full)],
  }));
  const exact = named.filter((entry) => entry.forms.includes(folded));
  if (exact.length > 0) return exact.length === 1 ? exact.at(0)?.id : undefined;
  const prefix = named.filter((entry) => entry.forms.some((form) => form.startsWith(folded)));
  return prefix.length === 1 ? prefix.at(0)?.id : undefined;
}

/** Whether an error is the server's answer with this status. */
export function hasStatus(error: unknown, status: number): boolean {
  return isYankiApiError(error) && error.reason === 'http' && error.status === status;
}
