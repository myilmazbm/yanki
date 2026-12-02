import { act, renderHook } from '@testing-library/react';
import type { ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { ChatClientProvider, usePresenceInterest } from '../src/index.js';
import { FakeChat } from './fake-client.js';

describe('presence interest', () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });
  afterEach(() => {
    vi.useRealTimers();
  });

  test('the first change goes at once, later ones within a second go together at its end', async () => {
    const chat = new FakeChat();
    const sent: string[][] = [];
    Object.assign(chat.client, {
      subscribePresence: (ids: readonly string[]) => {
        sent.push([...ids]);
        return Promise.resolve();
      },
    });
    const wrapper = ({ children }: { children: ReactNode }) => (
      <ChatClientProvider client={chat.client}>{children}</ChatClientProvider>
    );
    const { rerender } = renderHook(
      ({ ids }: { ids: string[] }) => {
        usePresenceInterest(ids);
      },
      {
        wrapper,
        initialProps: { ids: ['a'] },
      },
    );
    await act(async () => {
      await Promise.resolve();
    });
    expect(sent).toEqual([['a']]);

    // A list that learns its rows one by one: nothing goes until the window ends, then the union.
    rerender({ ids: ['a', 'b'] });
    await act(() => vi.advanceTimersByTimeAsync(300));
    rerender({ ids: ['a', 'b', 'c'] });
    await act(() => vi.advanceTimersByTimeAsync(699));
    expect(sent).toEqual([['a']]);
    await act(() => vi.advanceTimersByTimeAsync(1));
    expect(sent).toEqual([['a'], ['a', 'b', 'c']]);

    // A change that comes back to what was sent before the window ends sends nothing.
    rerender({ ids: ['a', 'b'] });
    await act(() => vi.advanceTimersByTimeAsync(100));
    rerender({ ids: ['a', 'b', 'c'] });
    await act(() => vi.advanceTimersByTimeAsync(2_000));
    expect(sent).toHaveLength(2);

    // The wall clock steps back a minute: a change still goes within the window.
    vi.setSystemTime(Date.now() - 60_000);
    rerender({ ids: ['a'] });
    await act(() => vi.advanceTimersByTimeAsync(1_000));
    expect(sent).toEqual([['a'], ['a', 'b', 'c'], ['a']]);
  });
});
