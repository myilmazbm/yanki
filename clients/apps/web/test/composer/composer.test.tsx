// The writing field: Enter and Shift+Enter, the length limit, drafts per conversation that survive
// a switch, belong to one user and go with sign-out.
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { DEFAULT_MESSAGE_LIMITS } from '@yanki/core';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { Composer } from '../../src/features/composer/index.ts';
import { DraftStore, watchSession } from '../../src/features/composer/drafts.ts';
import type * as Lifecycle from '../../src/platform/lifecycle.ts';
import type { SessionState } from '../../src/platform/lifecycle.ts';
import { CONVERSATION, FakeChat, providers, SELF } from '../timeline/chat.tsx';

const OTHER_CONVERSATION = '0193a2b4-0000-7000-8000-0000000000c2';

const SIGNED_IN: SessionState = {
  status: 'signed-in',
  session: {
    sessionId: SELF,
    userId: SELF,
    homeDomain: 'corp.example',
    displayName: 'Test User',
    isOrgAdmin: false,
  },
};

// The app's session state as the drafts read it (they write only while signed in).
const session = vi.hoisted((): { now: SessionState } => ({ now: { status: 'unknown' } }));
vi.mock('../../src/platform/lifecycle.ts', async (original) => ({
  ...(await original<typeof Lifecycle>()),
  getSessionState: () => session.now,
}));

beforeEach(() => {
  window.localStorage.clear();
  session.now = SIGNED_IN;
});
afterEach(cleanup);

function field(): HTMLTextAreaElement {
  return screen.getByRole<HTMLTextAreaElement>('textbox');
}

test('Enter sends, Shift+Enter breaks the line; the field empties after sending', async () => {
  const chat = new FakeChat();
  render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  const user = userEvent.setup();
  await user.type(field(), 'first line{Shift>}{Enter}{/Shift}  second{Enter}');
  expect(chat.sends).toEqual(['first line\n  second']);
  expect(field().value).toBe('');
  expect(chat.typings.length).toBeGreaterThan(0);
  // An empty field sends nothing.
  await user.type(field(), '   {Enter}');
  expect(chat.sends).toHaveLength(1);
});

test('over the announced length nothing is sent', async () => {
  const chat = new FakeChat();
  chat.publish({ limits: { ...DEFAULT_MESSAGE_LIMITS, maxBodyLength: 10 } });
  render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  const user = userEvent.setup();
  await user.type(field(), 'eleven char{Enter}');
  expect(chat.sends).toEqual([]);
  expect(field().getAttribute('aria-invalid')).toBe('true');
  expect(screen.getByText('11 / 10')).toBeDefined();
});

test('a message that could not be queued comes back into the field', async () => {
  const chat = new FakeChat();
  chat.sendFails = true;
  render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  const user = userEvent.setup();
  await user.type(field(), 'keep me{Enter}');
  expect(field().value).toBe('keep me');
});

test('drafts: kept per conversation across a switch, never shown to another user', async () => {
  const chat = new FakeChat();
  const { rerender } = render(<Composer conversationId={CONVERSATION} />, {
    wrapper: providers(chat),
  });
  const user = userEvent.setup();
  await user.type(field(), 'half written');
  rerender(<Composer conversationId={OTHER_CONVERSATION} />);
  expect(field().value).toBe('');
  rerender(<Composer conversationId={CONVERSATION} />);
  expect(field().value).toBe('half written');

  const store = new DraftStore(window.localStorage);
  expect(store.read(SELF, CONVERSATION)).toBe('half written');
  expect(store.read('0193a2b4-0000-7000-8000-0000000000ff', CONVERSATION)).toBe('');
  // Reading as another user dropped them.
  expect(store.read(SELF, CONVERSATION)).toBe('');
});

test('drafts go with a sign-out and a revoked session, and stay when it expired', () => {
  const store = new DraftStore(window.localStorage, () => true);
  let state: SessionState = { status: 'unknown' };
  const listeners = new Set<() => void>();
  const watched = {
    subscribe: (listener: () => void) => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    get: () => state,
  };
  const move = (next: SessionState) => {
    state = next;
    for (const listener of listeners) listener();
  };
  watchSession(store, watched);
  for (const [ended, kept] of [
    ['expired', true],
    ['revoked', false],
    [undefined, false],
  ] as const) {
    move(SIGNED_IN);
    store.write(SELF, CONVERSATION, 'text', 1);
    move(ended === undefined ? { status: 'signed-out' } : { status: 'signed-out', ended });
    expect(store.read(SELF, CONVERSATION)).toBe(kept ? 'text' : '');
  }
  // The page loaded without a session: kept, unless the check says it was revoked (P18 (b)),
  // also when that state is already there as the watching starts.
  for (const [reason, kept] of [
    [undefined, true],
    ['revoked', false],
  ] as const) {
    state = { status: 'unknown' };
    store.write(SELF, CONVERSATION, 'text', 1);
    const check = reason === undefined ? { status: 'none' } : { status: 'none', reason };
    state = { status: 'signed-out', check } as SessionState;
    watchSession(store, watched)();
    expect(store.read(SELF, CONVERSATION)).toBe(kept ? 'text' : '');
  }
});

test('the open field does not write its draft back after the session ended', async () => {
  const chat = new FakeChat();
  const { unmount } = render(<Composer conversationId={CONVERSATION} />, {
    wrapper: providers(chat),
  });
  await userEvent.setup().type(field(), 'secret draft');
  // The sign-out deleted the drafts and the shell goes away with the field in it.
  session.now = { status: 'signed-out' };
  new DraftStore(window.localStorage).clear();
  unmount();
  expect(window.localStorage.getItem('yanki.composer.drafts')).toBeNull();
});
