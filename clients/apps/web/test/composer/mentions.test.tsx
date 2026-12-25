// Mentions in the writing field (T4, K6): the token and the typed list sent as the protocol says,
// who is offered "everyone", a reply sent with its parent, nothing offered below feature level 3.
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { DirectoryUser } from '@yanki/core';
import { afterEach, beforeAll, expect, test, vi } from 'vitest';
import { Composer } from '../../src/features/composer/index.ts';
import { fromWire, mentionQuery, toWire } from '../../src/features/composer/mentionText.ts';
import { CONVERSATION, FakeChat, OTHER, providers, SELF, loadParts } from '../timeline/chat.tsx';

// The lazy parts are loaded before any test renders one.
beforeAll(loadParts);

afterEach(cleanup);

const ALI = '0193a2b4-0000-7000-8000-0000000000a1';
const ALIVE = '0193a2b4-0000-7000-8000-0000000000a2';

test('the field form and the wire form: tokens, longest label first, an edited label is text', () => {
  const picked = [
    { id: ALI, label: '@Ali' },
    { id: ALIVE, label: '@Ali Veli' },
    { id: 'everyone', label: '@kanal' },
  ];
  expect(toWire('@Ali Veli ve @Ali, @kanal; @Alican değil', picked)).toEqual({
    body: `<@${ALIVE}> ve <@${ALI}>, <@everyone>; @Alican değil`,
    mentions: { userIds: [ALI, ALIVE], everyone: true },
  });
  // A label edited away is no longer a mention, and is not in the list.
  expect(toWire('@Al merhaba', picked)).toEqual({
    body: '@Al merhaba',
    mentions: { userIds: [], everyone: false },
  });
  // An edit: only the listed ids are mentions; an unlisted or escaped token stays its text.
  const edit = fromWire(
    `<@${ALI}> ve <@${ALIVE}> \\<@${ALI}>`,
    { userIds: [ALI], everyone: false },
    (id) => (id === ALI ? '@Ali' : '@?'),
  );
  expect(edit.text).toBe(`@Ali ve <@${ALIVE}> \\<@${ALI}>`);
  expect(toWire(edit.text, edit.picked).body).toBe(`<@${ALI}> ve <@${ALIVE}> \\<@${ALI}>`);
  // The query being typed: after a space or at the start, not inside a word or an address.
  expect(mentionQuery('selam @al', 9)).toEqual({ start: 6, query: 'al' });
  expect(mentionQuery('a@corp.example', 14)).toBeUndefined();
  expect(mentionQuery('@ali\nx', 6)).toBeUndefined();
});

function field(): HTMLTextAreaElement {
  return screen.getByRole<HTMLTextAreaElement>('textbox');
}

test('@ offers the members by name; a pick sends the token and the typed list', async () => {
  const chat = new FakeChat();
  chat.patch({ type: 'group', title: 'Ekip' });
  chat.members = [
    { userId: SELF, role: 'member' },
    { userId: OTHER, role: 'member' },
    { userId: ALI, role: 'member' },
  ];
  render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  const user = userEvent.setup();
  await user.type(field(), 'bak @name');
  // The fake directory names a user `Name <last two characters>`; the user is not offered.
  const list = await screen.findByRole('listbox');
  await waitFor(() => {
    expect(list.querySelectorAll('[role="option"]')).toHaveLength(2);
  });
  expect(screen.queryByRole('option', { name: /Name 0a/ })).toBeNull();
  expect(field().getAttribute('aria-expanded')).toBe('true');
  // Down to the second (Name a1), Enter picks it.
  await user.keyboard('{ArrowDown}{Enter}');
  expect(field().value).toBe('bak @Name a1 ');
  await user.type(field(), 'tamam{Enter}');
  expect(chat.sendsWith).toEqual([
    [`bak <@${ALI}> tamam`, undefined, { userIds: [ALI], everyone: false }],
  ]);
});

/** A key typed as the browser does: the text goes in at the caret, then `input`. */
function typeAtCaret(element: HTMLTextAreaElement, text: string): void {
  act(() => {
    element.setRangeText(text, element.selectionStart, element.selectionEnd, 'end');
    element.dispatchEvent(new Event('input', { bubbles: true }));
  });
}

test('a key typed at once after a pick stays where it was typed', async () => {
  const chat = new FakeChat();
  chat.patch({ type: 'group', title: 'Ekip' });
  chat.members = [{ userId: ALI, role: 'member' }];
  render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  const user = userEvent.setup();
  await user.type(field(), '@name');
  const option = await screen.findByRole('option', { name: /Name a1/ });
  // The pick and the next key in the same task: no timer may run between them.
  act(() => {
    option.click();
  });
  typeAtCaret(field(), 'n');
  // Whatever the pick left for later runs now, before the rest is typed.
  await act(() => new Promise<void>((resolve) => setTimeout(resolve, 0)));
  typeAtCaret(field(), 'otlara');
  expect(field().value).toBe('@Name a1 notlara');
  expect(document.activeElement).toBe(field());
});

test('punctuation or an apostrophe typed at once after a pick takes the place of its space', async () => {
  const chat = new FakeChat();
  chat.patch({ type: 'group', title: 'Ekip' });
  chat.members = [{ userId: ALI, role: 'member' }];
  render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  const user = userEvent.setup();
  const pick = async (): Promise<void> => {
    await user.keyboard('@name');
    await screen.findByRole('option', { name: /Name a1/ });
    await user.keyboard('{Enter}');
  };
  await user.click(field());
  await pick();
  await user.keyboard('.');
  expect(field().value).toBe('@Name a1.');
  expect(field().selectionStart).toBe('@Name a1.'.length);
  await user.keyboard(' ');
  // A Turkish suffix after an apostrophe.
  await pick();
  await user.keyboard("'a");
  expect(field().value).toBe("@Name a1. @Name a1'a");
  // The caret moved away and back: the space stays.
  await user.keyboard(' ');
  await pick();
  await user.keyboard('{ArrowLeft}{ArrowRight}.');
  expect(field().value).toBe("@Name a1. @Name a1'a @Name a1 .");
  await user.keyboard('{Enter}');
  expect(chat.sendsWith).toEqual([
    [`<@${ALI}>. <@${ALI}>'a <@${ALI}> .`, undefined, { userIds: [ALI], everyone: false }],
  ]);
});

test('a dead-key apostrophe (a composition) right after a pick takes the place of its space', async () => {
  const chat = new FakeChat();
  chat.patch({ type: 'group', title: 'Ekip' });
  chat.members = [{ userId: ALI, role: 'member' }];
  render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  const user = userEvent.setup();
  await user.click(field());
  await user.keyboard('@name');
  await screen.findByRole('option', { name: /Name a1/ });
  await user.keyboard('{Enter}');
  expect(field().value).toBe('@Name a1 ');
  // Chromium on Windows: the composition's last input still says isComposing, then it ends.
  fireEvent.compositionStart(field());
  fireEvent.input(field(), {
    target: { value: "@Name a1 '" },
    inputType: 'insertCompositionText',
    isComposing: true,
  });
  fireEvent.compositionEnd(field());
  expect(field().value).toBe("@Name a1'");
  expect(field().selectionStart).toBe("@Name a1'".length);
});

/** A group with one other person, `Name a1`. */
function groupOfOne(): FakeChat {
  const chat = new FakeChat();
  chat.patch({ type: 'group', title: 'Ekip' });
  chat.members = [{ userId: ALI, role: 'member' }];
  return chat;
}

const expanded = (): string | null => field().getAttribute('aria-expanded');

test('after a pick the list is closed and Enter sends; a broken label is offered again', async () => {
  const chat = groupOfOne();
  render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  const user = userEvent.setup();
  await user.type(field(), '@name');
  await screen.findByRole('option', { name: /Name a1/ });
  await user.keyboard('{Enter}');
  expect(expanded()).toBe('false');
  expect(screen.queryByRole('listbox')).toBeNull();
  expect(field().hasAttribute('aria-activedescendant')).toBe(false);

  // A second one after it, and text before both: each picked place stays closed.
  await user.keyboard('@name');
  await screen.findByRole('option', { name: /Name a1/ });
  await user.keyboard('{Enter}{Home}ah {End}');
  expect(field().value).toBe('ah @Name a1 @Name a1 ');
  expect(expanded()).toBe('false');
  // Its space deleted, the name is whole: nothing is offered. A broken name is no mention any
  // more: people are offered for it again.
  await user.keyboard('{Backspace}');
  expect(expanded()).toBe('false');
  await user.keyboard('{Backspace}');
  await screen.findByRole('option', { name: /Name a1/ });
  await user.keyboard('{Tab}');
  expect(expanded()).toBe('false');

  await user.keyboard('{Enter}');
  expect(chat.sendsWith).toEqual([
    [`ah <@${ALI}> <@${ALI}>`, undefined, { userIds: [ALI], everyone: false }],
  ]);
});

test('a draft that ends in a mention comes back with the list closed: Enter sends it', async () => {
  const chat = groupOfOne();
  const first = render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  const user = userEvent.setup();
  await user.type(field(), '@name');
  await screen.findByRole('option', { name: /Name a1/ });
  await user.keyboard('{Enter}');
  first.unmount();
  render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  expect(expanded()).toBe('false');
  await user.type(field(), '{Enter}');
  expect(chat.sendsWith).toHaveLength(1);
});

test('Escape closes the list for that @ only: one typed anew or a new message offers again', async () => {
  const chat = groupOfOne();
  render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  const user = userEvent.setup();
  await user.type(field(), '@n');
  await screen.findByRole('option', { name: /Name a1/ });
  await user.keyboard('{Escape}');
  expect(expanded()).toBe('false');
  // The same @: closed while its name goes on, and when text before it moves it.
  await user.keyboard('a{Home}x {End}');
  expect(field().value).toBe('x @na');
  expect(expanded()).toBe('false');

  // Deleted and typed anew at the same place.
  await user.keyboard('{Backspace}{Backspace}{Backspace}@');
  await screen.findByRole('option', { name: /Name a1/ });
  await user.keyboard('{Escape}n');
  expect(expanded()).toBe('false');
  // The whole text selected and typed over: a new one too.
  await user.keyboard('{Control>}a{/Control}@');
  expect(field().value).toBe('@');
  await screen.findByRole('option', { name: /Name a1/ });

  // Sent as text after an Escape; the next message offers people at the same place.
  await user.keyboard('{Escape}{Enter}');
  expect(chat.sendsWith).toHaveLength(1);
  expect(field().value).toBe('');
  await user.keyboard('@');
  await screen.findByRole('option', { name: /Name a1/ });
});

/** A group of 201: people come from the directory's search, answered by the test. */
function groupOfMany() {
  const chat = new FakeChat();
  chat.patch({ type: 'group', title: 'Kurum' });
  chat.members = Array.from({ length: 201 }, (_, index) => ({
    userId: `0193a2b4-0000-7000-8000-${String(index).padStart(12, '0')}`,
    role: 'member',
  }));
  const asked: string[] = [];
  let answer: { ok: (users: DirectoryUser[]) => void; fail: (error: Error) => void } | undefined;
  Object.assign(chat.client, {
    directoryApi: {
      search: (query: string) => {
        asked.push(query);
        return new Promise<DirectoryUser[]>((ok, fail) => {
          answer = { ok, fail };
        });
      },
    },
  });
  const zeynep = { id: chat.members[7]?.userId ?? '', displayName: 'Zeynep Kaya', active: true };
  return { chat, asked, zeynep, answer: () => answer };
}

test('Enter waits for the people of the @ as typed: neither sent nor picked before the answer', async () => {
  const { chat, asked, zeynep, answer } = groupOfMany();
  render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  const user = userEvent.setup();
  await user.type(field(), '@zey{Enter}');
  await waitFor(() => {
    expect(asked).toEqual(['zey']);
  });
  await user.keyboard('{Enter}');
  expect(chat.sends).toEqual([]);
  expect(field().value).toBe('@zey');

  act(() => answer()?.ok([zeynep]));
  await screen.findByRole('option', { name: /Zeynep/ });
  // One more letter: she still matches and stays drawn, but the answer to this text is on its way.
  await user.keyboard('n');
  expect(screen.getByRole('option', { name: /Zeynep/ }).getAttribute('aria-selected')).toBe(
    'false',
  );
  await user.keyboard('{Enter}');
  expect(field().value).toBe('@zeyn');
  await waitFor(() => {
    expect(asked).toEqual(['zey', 'zeyn']);
  });
  act(() => answer()?.ok([zeynep]));
  await waitFor(() => {
    expect(field().hasAttribute('aria-activedescendant')).toBe(true);
  });
  await user.keyboard('{Enter}{Enter}');
  expect(chat.sendsWith).toEqual([
    [`<@${zeynep.id}>`, undefined, { userIds: [zeynep.id], everyone: false }],
  ]);
});

test('a directory that fails holds no message back: Enter sends the text as typed', async () => {
  const { chat, asked, answer } = groupOfMany();
  render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  const user = userEvent.setup();
  await user.type(field(), '@zey');
  await waitFor(() => {
    expect(asked).toEqual(['zey']);
  });
  await user.keyboard('{Enter}');
  expect(chat.sends).toEqual([]);
  await act(async () => {
    answer()?.fail(new Error('unreachable'));
    await Promise.resolve();
  });
  await user.keyboard('{Enter}');
  expect(chat.sends).toEqual(['@zey']);
});

test('names that do not come hold Enter for a moment only', async () => {
  const chat = groupOfOne();
  // The directory cache asks again by itself and tells nobody that it failed.
  vi.spyOn(chat.directory, 'request').mockReturnValue(undefined);
  vi.useFakeTimers({ shouldAdvanceTime: true });
  try {
    render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime.bind(vi) });
    await user.type(field(), '@name{Enter}');
    expect(chat.sends).toEqual([]);
    await act(() => vi.advanceTimersByTimeAsync(3_000));
    await user.keyboard('{Enter}');
    expect(chat.sends).toEqual(['@name']);
  } finally {
    vi.useRealTimers();
  }
});

test('a restored draft keeps its picks and labels; token-shaped text typed by the user stays text', async () => {
  const chat = new FakeChat();
  chat.patch({ type: 'group', title: 'Ekip' });
  chat.members = [{ userId: ALI, role: 'member' }];
  const first = render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  const user = userEvent.setup();
  await user.type(field(), '@name');
  await screen.findByRole('option', { name: /Name a1/ });
  await user.keyboard('{Enter}');
  await user.type(field(), `<@everyone> <@${OTHER}>`);
  first.unmount();

  // Switching away and back: the same text, the pick still a pick, the typed tokens still text.
  render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  expect(field().value).toBe(`@Name a1 <@everyone> <@${OTHER}>`);
  await user.type(field(), '{Enter}');
  expect(chat.sendsWith).toEqual([
    [`<@${ALI}> <@everyone> <@${OTHER}>`, undefined, { userIds: [ALI], everyone: false }],
  ]);
});

test('everyone is offered up to the announced size, beyond it to owners and admins only; never in a DM', async () => {
  const chat = new FakeChat();
  chat.patch({ type: 'group', role: 'member' });
  chat.members = [
    { userId: SELF, role: 'member' },
    { userId: OTHER, role: 'member' },
  ];
  const { unmount } = render(<Composer conversationId={CONVERSATION} />, {
    wrapper: providers(chat),
  });
  const user = userEvent.setup();
  await user.type(field(), '@');
  await screen.findByRole('option', { name: /Name 0b/ });
  await screen.findByRole('option', { name: /@kanal|@channel/ });
  await user.keyboard('{Enter}hepiniz{Enter}');
  expect(chat.sendsWith.at(-1)).toEqual([
    '<@everyone> hepiniz',
    undefined,
    { userIds: [], everyone: true },
  ]);
  unmount();

  // Over `everyoneMaxMembers` as a member: not offered; as an admin: offered.
  chat.publish({ limits: { ...chat.client.store.getState().limits, everyoneMaxMembers: 1 } });
  const second = render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  await user.type(field(), '@');
  await screen.findByRole('option', { name: /Name 0b/ });
  expect(screen.queryByRole('option', { name: /@kanal|@channel/ })).toBeNull();
  second.unmount();
  chat.patch({ role: 'admin' });
  const third = render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  await user.type(field(), '@');
  await screen.findByRole('option', { name: /@kanal|@channel/ });
  third.unmount();

  chat.patch({ type: 'dm', role: 'owner' });
  render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  await user.type(field(), '@');
  await screen.findByRole('option', { name: /Name 0b/ });
  expect(screen.queryByRole('option', { name: /@kanal|@channel/ })).toBeNull();
});

test('a thread field sends its replies with the parent; below level 3 it is closed and offers no one', async () => {
  const chat = new FakeChat();
  chat.members = [{ userId: OTHER, role: 'member' }];
  const root = '0193a2b4-0000-7000-9000-000000000005';
  render(<Composer conversationId={CONVERSATION} parentId={root} />, {
    wrapper: providers(chat),
  });
  const user = userEvent.setup();
  await user.type(field(), 'yanıt{Enter}');
  expect(chat.sendsWith).toEqual([['yanıt', root, undefined]]);

  act(() => {
    chat.publish({ featureLevel: 2 });
  });
  expect(field().disabled).toBe(true);
  cleanup();
  render(<Composer conversationId={CONVERSATION} />, { wrapper: providers(chat) });
  await user.type(field(), '@na');
  expect(screen.queryByRole('listbox')).toBeNull();
  expect(field().getAttribute('aria-expanded')).toBe('false');
});
