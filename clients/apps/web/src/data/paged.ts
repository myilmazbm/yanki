import type { Page, PageQuery } from '@yanki/core';
import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';
import { isHttpAnswer, useRetryOnReconnect } from './reconnect.ts';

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
  /** What failed: the read from the first page (a refresh too), or the next page. */
  readonly failedOn?: 'start' | 'more';
}

/**
 * A list endpoint (the M3 lists, the admin API's) read page by page by its opaque cursor (docs/protocol.md "Sayfalama"): the first
 * page when `key` changes, the next on `loadMore`. An answer to an older key or an older refresh is
 * dropped. A refresh reads again as many pages as are shown and keeps the shown items until all of
 * them have arrived, so a list paged forward does not fall back to its first page on a timer.
 * A read that failed without an answer of the server (no connection) is repeated by itself when
 * the connection returns, once per return (P20 (ha) 5): the next page alone when that is what
 * failed (the pages shown are not read again), else the read from the start. A read the server
 * answered with an error, and a list that never failed, are left alone: "Try again" is the screen's.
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

  const fail = useCallback((forKey: string, error: unknown, failedOn: 'start' | 'more') => {
    setState((previous) =>
      previous.key === forKey
        ? { ...previous, status: 'failed', error, failedOn }
        : {
            key: forKey,
            items: [],
            cursor: undefined,
            pages: 0,
            status: 'failed',
            error,
            failedOn: 'start',
          },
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
          const page = await readRef.current(cursor === undefined ? { limit } : { limit, cursor });
          if (mine !== generation.current) return;
          items.push(...page.items);
          cursor = page.nextCursor;
          read += 1;
        } while (cursor !== undefined && read < pages);
        setState({ key: forKey, items, cursor, pages: read, status: 'ready', error: undefined });
      };
      run().catch((error: unknown) => {
        if (mine !== generation.current) return;
        fail(forKey, error, 'start');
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

  const loadMore = useCallback(() => {
    const shown = stateRef.current;
    if (shown.key !== key || shown.cursor === undefined || shown.status === 'more') return;
    const cursor = shown.cursor;
    const more = { ...shown, status: 'more' as const };
    stateRef.current = more;
    setState((previous) => (previous.key === key ? { ...previous, status: 'more' } : previous));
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
        fail(key, error, 'more');
      },
    );
  }, [key, limit, fail]);

  useRetryOnReconnect(() => {
    const shown = stateRef.current;
    if (shown.key !== key || shown.status !== 'failed' || isHttpAnswer(shown.error)) return;
    if (shown.failedOn === 'more' && shown.cursor !== undefined) loadMore();
    else refresh();
  });

  const current = state.key === key ? state : undefined;
  return {
    items: current?.items ?? [],
    status: current?.status ?? 'loading',
    hasMore: current?.cursor !== undefined,
    error: current?.error,
    loadMore,
    refresh,
    replace: (match, next) => {
      setState((previous) => ({
        ...previous,
        items: previous.items.map((item) => (match(item) ? next : item)),
      }));
    },
  };
}
