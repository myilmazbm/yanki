// The writing field: Enter and Shift+Enter, the length limit, drafts per conversation that survive
// a switch and a reload in the user's own local store, and are not written once it closes.
import { act, cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { DEFAULT_MESSAGE_LIMITS } from '@yanki/core';
import { DRAFTS_KEY, DraftStore } from '@yanki/hooks';
import { afterEach, beforeAll, expect, test, vi } from 'vitest';
import { OutdatedContext } from '../../src/data/index.ts';
import { Composer } from '../../src/features/composer/index.ts';
import { filesBridge } from '../../src/files/hand.ts';
import type { Sending } from '../../src/files/hand.ts';
import {
  CONVERSATION,
  FakeChat,
  OTHER_CONVERSATION,
  providers,
  loadParts,
} from '../timeline/chat.tsx';

// The lazy parts are loaded before any test renders one.
beforeAll(loadParts);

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

test('a send that fails after the user typed again puts its text above the new typing', async () => {
  const chat = new FakeChat();
  let fail: (reason: Error) => void = () => undefined;
  vi.spyOn(chat.client, 'send').mockReturnValue(
    new Promise<string>((_, reject) => {
      fail = reject;
    }),
  );
  render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  const user = userEvent.setup();
  await user.type(field(), 'first{Enter}');
  await user.type(field(), 'second');
  await act(async () => {
    fail(new Error('storage failed'));
    await Promise.resolve();
  });
  expect(field().value).toBe('first\nsecond');
  // The caret stays after the new typing.
  await user.type(field(), '!');
  expect(field().value).toBe('first\nsecond!');
});

test('a send that fails after the user left the conversation comes back as its draft', async () => {
  const chat = new FakeChat();
  let fail: (reason: Error) => void = () => undefined;
  vi.spyOn(chat.client, 'send').mockReturnValue(
    new Promise<string>((_, reject) => {
      fail = reject;
    }),
  );
  const { rerender } = render(<Composer conversationId={CONVERSATION} />, {
    wrapper: providers(chat),
  });
  await userEvent.setup().type(field(), 'lost?{Enter}');
  rerender(<Composer conversationId={OTHER_CONVERSATION} />);
  await act(async () => {
    fail(new Error('storage failed'));
    await Promise.resolve();
  });
  rerender(<Composer conversationId={CONVERSATION} />);
  expect(field().value).toBe('lost?');
});

test('an out-of-date tab keeps the text readable and never says to try again', async () => {
  const chat = new FakeChat();
  const Wrapper = providers(chat);
  render(
    <Wrapper>
      <OutdatedContext value={true}>
        <Composer conversationId={CONVERSATION} />
      </OutdatedContext>
    </Wrapper>,
  );
  const user = userEvent.setup();
  expect(field().readOnly).toBe(true);
  await user.type(field(), 'late{Enter}');
  expect(chat.sends).toEqual([]);
  expect(screen.getAllByText(/reload|yeniden yükleyin/i).length).toBeGreaterThan(0);
  expect(screen.queryByText(/try again|yeniden deneyin/i)).toBeNull();
});

test('drafts: kept per conversation across a switch and a reload, in the user store', async () => {
  const chat = new FakeChat();
  const { rerender, unmount } = render(<Composer conversationId={CONVERSATION} />, {
    wrapper: providers(chat),
  });
  const user = userEvent.setup();
  await user.type(field(), 'half written');
  rerender(<Composer conversationId={OTHER_CONVERSATION} />);
  expect(field().value).toBe('');
  rerender(<Composer conversationId={CONVERSATION} />);
  expect(field().value).toBe('half written');
  unmount();

  // Written to the user's local store (deleted with it), not to the browser's plain storage.
  await chat.drafts.flush();
  expect(window.localStorage.length).toBe(0);
  expect(chat.kv.get(DRAFTS_KEY)).toContain('half written');
  // The next start of the same user's engine reads them again.
  const reloaded = new DraftStore({ kv: chat.kvStore });
  await reloaded.load();
  expect(reloaded.get(CONVERSATION)).toBe('half written');
});

test('a closed draft store writes nothing more (the engine stopped: the session ended)', async () => {
  const chat = new FakeChat();
  render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  await userEvent.setup().type(field(), 'secret draft');
  await act(() => chat.drafts.close());
  const before = chat.kv.get(DRAFTS_KEY);
  // The field still on screen while the shell goes away changes it once more.
  chat.drafts.set(CONVERSATION, 'written after the end');
  await chat.drafts.flush();
  expect(chat.kv.get(DRAFTS_KEY)).toBe(before);
});

test('a caption that comes back after the user left and returned lands in the field on the page', async () => {
  const chat = new FakeChat();
  // The field holds a file set that is still uploading: the send takes the text with it.
  let sent: Sending | undefined;
  filesBridge.setSender((_, sending) => {
    sent = sending;
    return true;
  });
  try {
    const { rerender } = render(<Composer conversationId={CONVERSATION} />, {
      wrapper: providers(chat),
    });
    await userEvent.setup().type(field(), 'see attached{Enter}');
    expect(field().value).toBe('');
    expect(chat.sends).toEqual([]);
    // Away and back: a new field is on the page.
    rerender(<Composer conversationId={OTHER_CONVERSATION} />);
    rerender(<Composer conversationId={CONVERSATION} />);
    expect(field().value).toBe('');
    // The upload failed and the person removed the file: the caption comes back to this field.
    act(() => {
      sent?.back();
    });
    expect(field().value).toBe('see attached');
    await userEvent.setup().type(field(), '!');
    expect(field().value).toBe('see attached!');
  } finally {
    filesBridge.setSender(() => false);
  }
});
