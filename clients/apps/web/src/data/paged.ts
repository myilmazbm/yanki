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
  /** Reads the shown pages again (after a change, on a timer). */
  readonly refresh: () => void;
  /** Replaces one item in place (a write's answer). */
  readonly replace: (match: (item: T) => boolean, next: T) => void;
}

interface PagedState<T> {
  readonly key: string;
  readonly items: readonly T[];
  readonly cursor: string | undefined;
  /** How many pages `items` holds: what a refresh reads again. */
  readonly pages: number;
  readonly status: PagedStatus;
  readonly error: unknown;
}

/**
 * A list endpoint (the M3 lists, the admin API's) read page by page by its opaque cursor (docs/protocol.md "Sayfalama"): the first
 * page when `key` changes, the next on `loadMore`. An answer to an older key or an older refresh is
 * dropped. A refresh reads again as many pages as are shown and keeps the shown items until all of
 * them have arrived, so a list paged forward does not fall back to its first page on a timer.
 */
export function usePaged<T>(
  key: string,
  read: (page: PageQuery) => Promise<Page<T>>,
  limit: number,
): Paged<T> {
  const [state, setState] = useState<PagedState<T>>({
    key,
    items: [],
    cursor: undefined,
    pages: 0,
    status: 'loading',
    error: undefined,
  });
  const generation = useRef(0);
  const readRef = useRef(read);
  const stateRef = useRef(state);
  useLayoutEffect(() => {
    readRef.current = read;
    stateRef.current = state;
  });

  const fail = useCallback((forKey: string, error: unknown) => {
    setState((previous) =>
      previous.key === forKey
        ? { ...previous, status: 'failed', error }
        : { key: forKey, items: [], cursor: undefined, pages: 0, status: 'failed', error },
    );
  }, []);

  /** Reads pages 1..`pages` (fewer when the list ended) and replaces the items with them. */
  const readFromStart = useCallback(
    (forKey: string, pages: number) => {
      const mine = ++generation.current;
      const run = async () => {
        const items: T[] = [];
        let cursor: string | undefined;
        let read = 0;
        do {
          const page = await readRef.current(
            cursor === undefined ? { limit } : { limit, cursor },
          );
          if (mine !== generation.current) return;
          items.push(...page.items);
          cursor = page.nextCursor;
          read += 1;
        } while (cursor !== undefined && read < pages);
        setState({ key: forKey, items, cursor, pages: read, status: 'ready', error: undefined });
      };
      run().catch((error: unknown) => {
        if (mine !== generation.current) return;
        fail(forKey, error);
      });
    },
    [limit, fail],
  );

  useEffect(() => {
    readFromStart(key, 1);
  }, [key, readFromStart]);

  // Stable while the key is: a timer that refreshes is not restarted by every render.
  const refresh = useCallback(() => {
    const shown = stateRef.current;
    readFromStart(key, shown.key === key ? Math.max(1, shown.pages) : 1);
  }, [readFromStart, key]);

  const current = state.key === key ? state : undefined;
  return {
    items: current?.items ?? [],
    status: current?.status ?? 'loading',
    hasMore: current?.cursor !== undefined,
    error: current?.error,
    loadMore: () => {
      if (current?.cursor === undefined || current.status === 'more') return;
      const cursor = current.cursor;
      setState((previous) => ({ ...previous, status: 'more' }));
      const mine = ++generation.current;
      readRef.current({ limit, cursor }).then(
        (page) => {
          if (mine !== generation.current) return;
          setState((previous) =>
            previous.key === key
              ? {
                  key,
                  items: [...previous.items, ...page.items],
                  cursor: page.nextCursor,
                  pages: previous.pages + 1,
                  status: 'ready',
                  error: undefined,
                }
              : previous,
          );
        },
        (error: unknown) => {
          if (mine !== generation.current) return;
          fail(key, error);
        },
      );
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
