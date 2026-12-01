import { act, renderHook, waitFor } from '@testing-library/react';
import type { Page, PageQuery } from '@yanki/core';
import { expect, test } from 'vitest';
import { usePaged } from '../../src/data/paged.ts';

test('a refresh reads again the pages shown and keeps them until it has them all', async () => {
  const all = Array.from({ length: 5 }, (_, i) => `c${String(i)}`);
  const asked: (string | undefined)[] = [];
  let hold: (() => void) | undefined;
  const read = async (query: PageQuery): Promise<Page<string>> => {
    asked.push(query.cursor);
    if (hold !== undefined) await new Promise<void>((resolve) => (hold = resolve));
    const from = query.cursor === undefined ? 0 : Number(query.cursor);
    const to = from + (query.limit ?? 2);
    return to < all.length
      ? { items: all.slice(from, to), nextCursor: String(to) }
      : { items: all.slice(from, to) };
  };
  const { result } = renderHook(() => usePaged('k', read, 2));
  await waitFor(() => {
    expect(result.current.status).toBe('ready');
  });
  act(() => {
    result.current.loadMore();
  });
  await waitFor(() => {
    expect(result.current.items).toEqual(['c0', 'c1', 'c2', 'c3']);
  });

  asked.length = 0;
  hold = () => undefined;
  act(() => {
    result.current.refresh();
  });
  // While the first page is on its way, the shown list stays.
  expect(result.current.items).toEqual(['c0', 'c1', 'c2', 'c3']);
  act(() => {
    const release = hold;
    hold = undefined;
    release?.();
  });
  await waitFor(() => {
    expect(asked).toEqual([undefined, '2']);
  });
  await waitFor(() => {
    expect(result.current.status).toBe('ready');
  });
  expect(result.current.items).toEqual(['c0', 'c1', 'c2', 'c3']);
  expect(result.current.hasMore).toBe(true);
});
