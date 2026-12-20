// A day separator follows the local day: a conversation left open over midnight calls its messages
// "yesterday" the next morning. It read the clock in render once, and the React Compiler (which the
// build and these tests run) kept that first answer for the separator's life: yesterday's messages
// stayed under "today", above the new day's own "today" (m5-web-test-compiler).
import { cleanup, render, screen } from '@testing-library/react';
import { afterEach, beforeAll, beforeEach, expect, test, vi } from 'vitest';
import { ConversationTimeline } from '../../src/features/timeline/index.ts';
import { CONVERSATION, FakeChat, loadParts, message, providers } from './chat.tsx';

beforeAll(loadParts);

beforeEach(() => {
  // jsdom does not scroll; the list calls these.
  HTMLElement.prototype.scrollBy = () => undefined;
  HTMLElement.prototype.scrollTo = () => undefined;
  // Only the clock is faked: the midnight timer and the waits run in real time.
  vi.useFakeTimers({ toFake: ['Date'] });
});

afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

test("a separator drawn before midnight says 'yesterday' after it", async () => {
  vi.setSystemTime(new Date(2026, 2, 10, 23, 59, 59, 500));
  const chat = new FakeChat();
  chat.add(message(1, { createdAt: new Date(2026, 2, 10, 23, 30).getTime() }));
  render(<ConversationTimeline conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  await screen.findByRole('separator', { name: /^(Today|Bugün)$/, hidden: true });

  // Midnight passes while the conversation stays open (the list's timer fires a second after it).
  vi.setSystemTime(new Date(2026, 2, 11, 0, 0, 1));
  await screen.findByRole(
    'separator',
    { name: /^(Yesterday|Dün)$/, hidden: true },
    { timeout: 5_000 },
  );
  expect(screen.queryByRole('separator', { name: /^(Today|Bugün)$/, hidden: true })).toBeNull();
});
