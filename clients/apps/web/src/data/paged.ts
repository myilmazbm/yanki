import type { Page, PageQuery } from '@yanki/core';
import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';

export type PagedStatus = 'loading' | 'ready' | 'more' | 'failed';

export interface Paged<T> {
  readonly items: readonly T[];
  readonly status: PagedStatus;
  /** A next page exists. */
  readonly hasMore: boolean;
  /** The failure of the last read, for the screen's words. */
  readonly error: unknown;
  readonly loadMore: () => void;
  /** Reads the first page again (after a change, on a timer). */
  readonly refresh: () => void;
  /** Replaces one item in place (a write's answer). */
  readonly replace: (match: (item: T) => boolean, next: T) => void;
}

/**
 * A list endpoint (the M3 lists, the admin API's) read page by page by its opaque cursor (docs/protocol.md "Sayfalama"): the first
 * page when `key` changes, the next on `loadMore`. An answer to an older key or an older refresh is
 * dropped. A refresh keeps the shown items until its first page arrives, then starts over.
 */
export function usePaged<T>(
  key: string,
  read: (page: PageQuery) => Promise<Page<T>>,
  limit: number,
): Paged<T> {
  const [state, setState] = useState<{
    key: string;
    items: readonly T[];
    cursor: string | undefined;
    status: PagedStatus;
    error: unknown;
  }>({ key, items: [], cursor: undefined, status: 'loading', error: undefined });
  const generation = useRef(0);
  const readRef = useRef(read);
  useLayoutEffect(() => {
    readRef.current = read;
  });

  const fetchPage = useCallback(
    (forKey: string, cursor: string | undefined, append: boolean) => {
      const mine = ++generation.current;
      readRef.current(cursor === undefined ? { limit } : { limit, cursor }).then(
        (page) => {
          if (mine !== generation.current) return;
          setState((previous) => ({
            key: forKey,
            items:
              append && previous.key === forKey ? [...previous.items, ...page.items] : page.items,
            cursor: page.nextCursor,
            status: 'ready',
            error: undefined,
          }));
        },
        (error: unknown) => {
          if (mine !== generation.current) return;
          setState((previous) =>
            previous.key === forKey
              ? { ...previous, status: 'failed', error }
              : { key: forKey, items: [], cursor: undefined, status: 'failed', error },
          );
        },
      );
    },
    [limit],
  );

  useEffect(() => {
    fetchPage(key, undefined, false);
  }, [key, fetchPage]);

  // Stable while the key is: a timer that refreshes is not restarted by every render.
  const refresh = useCallback(() => {
    fetchPage(key, undefined, false);
  }, [fetchPage, key]);

  const current = state.key === key ? state : undefined;
  return {
    items: current?.items ?? [],
    status: current?.status ?? 'loading',
    hasMore: current?.cursor !== undefined,
    error: current?.error,
    loadMore: () => {
      if (current?.cursor === undefined || current.status === 'more') return;
      setState((previous) => ({ ...previous, status: 'more' }));
      fetchPage(key, current.cursor, true);
    },
    refresh,
    replace: (match, next) => {
      setState((previous) => ({
        ...previous,
        items: previous.items.map((item) => (match(item) ? next : item)),
      }));
    },
  };
}
