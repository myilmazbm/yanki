// The mention picker's code on a stalled connection: its import neither arrives nor fails.
import { act, cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, expect, test, vi } from 'vitest';
import { Composer } from '../../src/features/composer/index.ts';
import { CONVERSATION, FakeChat, providers } from '../timeline/chat.tsx';

vi.mock('../../src/features/composer/parts.ts', async () => {
  const { lazyPart } = await import('../../src/shell/lazyPart.ts');
  return {
    mentionPickerPart: lazyPart('MentionPicker', () => new Promise<never>(() => undefined)),
  };
});

afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

test('picker code that never comes holds Enter for a moment only', async () => {
  const chat = new FakeChat();
  vi.useFakeTimers({ shouldAdvanceTime: true });
  render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
  await user.type(screen.getByRole('textbox'), '@name{Enter}');
  expect(chat.sends).toEqual([]);
  await act(() => vi.advanceTimersByTimeAsync(3_000));
  await user.keyboard('{Enter}');
  expect(chat.sends).toEqual(['@name']);
});
