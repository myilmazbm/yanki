import { isYankiApiError } from '@yanki/core';
import type { DirectoryUser } from '@yanki/core';
import { useEffect, useState } from 'react';
import { useChatClient, useDirectoryCache } from '../../data/index.ts';

/** Typing pauses this long before a search goes out: one request per pause, not per key. */
export const SEARCH_DEBOUNCE_MS = 250;
/** The server's page (`limit` 1–50). */
const SEARCH_LIMIT = 20;
/** The server takes 1–100 code points after trimming. */
const MAX_QUERY_CODE_POINTS = 100;

export type PeopleSearch =
  | { readonly status: 'idle' }
  | { readonly status: 'searching'; readonly users: readonly DirectoryUser[] }
  | { readonly status: 'done'; readonly users: readonly DirectoryUser[] }
  | { readonly status: 'failed' | 'rate-limited'; readonly users: readonly DirectoryUser[] };

interface Answer {
  readonly query: string;
  readonly result: PeopleSearch;
}

const IDLE: PeopleSearch = { status: 'idle' };

/**
 * The directory search behind the people picker (`DirectoryApi.search`, K11 (b)): the query is
 * trimmed and cut to what the server takes; a request goes out only after typing paused for
 * {@link SEARCH_DEBOUNCE_MS}; an answer to an older query than the field holds now is dropped (the
 * API takes no abort signal, so a request already sent finishes but is never shown). The users an
 * answer brings are handed to the directory cache, so their names are known everywhere at once.
 * While a newer query waits, the previous results stay shown with `searching`.
 */
export function usePeopleSearch(query: string, enabled: boolean): PeopleSearch {
  const client = useChatClient();
  const directory = useDirectoryCache();
  const wanted = Array.from(query.trim()).slice(0, MAX_QUERY_CODE_POINTS).join('');
  const [answer, setAnswer] = useState<Answer>({ query: '', result: IDLE });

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
    }, SEARCH_DEBOUNCE_MS);
    return () => {
      live = false;
      clearTimeout(timer);
    };
  }, [client, directory, wanted, enabled]);

  if (!enabled || wanted === '') return IDLE;
  if (answer.query === wanted) return answer.result;
  return { status: 'searching', users: 'users' in answer.result ? answer.result.users : [] };
}
