// A message row's M3 parts against a hand-driven client: reactions with the pending layer and the
// unknown state, what a reaction re-renders, edit and delete through the actions, a refused change
// told near its message, the moderator's removal, and the row below feature level 3.
import { act, cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { MessageView } from '@yanki/core';
import { useState } from 'react';
import { afterEach, beforeAll, beforeEach, expect, test, vi } from 'vitest';
import { formatMessageLink, parseMessageLink } from '../../src/data/messageLink.ts';
import { MessageEditor } from '../../src/features/composer/MessageEditor.tsx';
import { ReactionBar, ReactionDetail } from '../../src/features/reactions/index.ts';
import { ReactButton } from '../../src/features/reactions/ReactButton.tsx';
import { ThreadSummary } from '../../src/features/threads/index.ts';
import {
  ConversationTimeline,
  MessageSlotsContext,
  OperationFailureAnnouncer,
} from '../../src/features/timeline/index.ts';
import type { MessageSlots, ReactionsPartProps } from '../../src/features/timeline/index.ts';
import { CONVERSATION, FakeChat, message, OTHER, providers, SELF, T0, loadParts } from './chat.tsx';

// The lazy parts are loaded before any test renders one.
beforeAll(loadParts);
// A whole test here types and opens menus for two to four seconds: its total is no claim, and five
// seconds is too near on a busy machine. Each wait inside keeps its one second.
vi.setConfig({ testTimeout: 30_000 });

beforeEach(() => {
  HTMLElement.prototype.scrollBy = () => undefined;
  HTMLElement.prototype.scrollTo = () => undefined;
  HTMLElement.prototype.scrollIntoView = () => undefined;
  vi.spyOn(document, 'hasFocus').mockReturnValue(true);
});
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

/**
 * What a screen reader reads of a row's status line, found by its visible phrase: the text of
 * the line without what is hidden from it (`aria-hidden`), a label standing for its content.
 */
function spokenStatus(row: string, phrase: RegExp): string {
  const line = within(rowOf(row)).getByText(phrase).closest('p');
  if (line === null) throw new Error('no status line');
  if (line.closest('[aria-hidden="true"]') !== null) return '';
  const spoken = (node: Node): string => {
    if (!(node instanceof Element)) return node.textContent ?? '';
    if (node.getAttribute('aria-hidden') === 'true') return '';
    const label = node.getAttribute('aria-label');
    if (label !== null) return label;
    return Array.from(node.childNodes, spoken).join('');
  };
  return spoken(line);
}

/** How often each message's reaction summary rendered (a row renders it with itself). */
const renders = new Map<string, number>();
function CountedReactions(props: ReactionsPartProps) {
  const id = props.view.id ?? '';
  renders.set(id, (renders.get(id) ?? 0) + 1);
  return <ReactionBar {...props} />;
}

function Screen({ opened, targetSeq }: { opened?: (rootId: string) => void; targetSeq?: bigint }) {
  const [slots] = useState<MessageSlots>(() => ({
    Reactions: CountedReactions,
    ReactButton,
    ReactionDetail,
    ThreadSummary,
    Editor: MessageEditor,
    openThread: (rootId) => opened?.(rootId),
  }));
  return (
    <MessageSlotsContext value={slots}>
      <OperationFailureAnnouncer />
      <ConversationTimeline conversationId={CONVERSATION} targetSeq={targetSeq} />
    </MessageSlotsContext>
  );
}

function rowOf(text: string): HTMLElement {
  const row = screen.getByText(text).closest('article');
  if (row === null) throw new Error(`no row for ${text}`);
  return row;
}

/** Opens a row's menu from the keyboard: its button is in the tab order while the row is focused. */
async function openMenu(user: ReturnType<typeof userEvent.setup>, row: HTMLElement): Promise<void> {
  await user.hover(row);
  const more = await within(row).findByRole('button', { name: /More|Diğer/, hidden: true });
  more.focus();
  await user.keyboard('{Enter}');
}

/** A control of a row by the start of its label (the chips' labels carry an emoji). */
function labelled(row: HTMLElement, prefix: string): HTMLElement | null {
  return (
    [...row.querySelectorAll<HTMLElement>('[aria-label]')].find((element) =>
      element.getAttribute('aria-label')?.startsWith(prefix),
    ) ?? null
  );
}

function control(row: HTMLElement, ...prefixes: string[]): HTMLElement {
  for (const prefix of prefixes) {
    const found = labelled(row, prefix);
    if (found !== null) return found;
  }
  throw new Error(`no control ${prefixes.join(' | ')}`);
}

/** A button of a row by its text. */
function buttonWith(row: HTMLElement, text: RegExp): HTMLElement {
  const button = within(row).getByText(text).closest('button');
  if (button === null) throw new Error(`no button ${String(text)}`);
  return button;
}

function patchView(chat: FakeChat, seq: number, patch: Partial<MessageView>): void {
  const target = message(seq);
  chat.viewPatches.set(target.id, patch);
  act(() => {
    chat.patch({
      messagesVersion: (chat.client.store.conversation(CONVERSATION)?.messagesVersion ?? 0) + 1,
    });
  });
}

test('reactions: counts, mine pressed, unknown calm, a click queues the right change, the layer shows at once; one row re-renders', async () => {
  renders.clear();
  const chat = new FakeChat();
  const thumbs = { emoji: '👍', count: 7, userIds: [OTHER] };
  chat.add(
    message(1, { reactions: [thumbs] }),
    message(2, { reactions: [{ emoji: '🎉', count: 2, userIds: [OTHER, SELF] }] }),
    message(3, { reactions: [{ emoji: '👀', count: 1, userIds: [OTHER] }] }),
  );
  // 1: the list of 👍 is incomplete and does not name the user: unknown. 2: complete, mine.
  chat.viewPatches.set(message(1).id, { myReactions: new Map([['👍', 'unknown']]) });
  chat.viewPatches.set(message(2).id, { myReactions: new Map([['🎉', 'yes']]) });
  render(<Screen />, { wrapper: providers(chat) });
  await screen.findByText('message 3');
  const unknown = control(rowOf('message 1'), '👍 7');
  expect(unknown.getAttribute('aria-pressed')).toBe('false');
  const mine = control(rowOf('message 2'), '🎉 2');
  expect(mine.getAttribute('aria-pressed')).toBe('true');

  const user = userEvent.setup();
  await user.click(unknown);
  await user.click(mine);
  expect(chat.changes).toEqual([
    ['addReaction', message(1).id, '👍'],
    ['removeReaction', message(2).id, '🎉'],
  ]);

  // The engine's pending layer for message 1 (an own add): pressed and marked as on its way, at
  // once; only that row renders again.
  renders.clear();
  patchView(chat, 1, {
    myReactions: new Map([['👍', 'unknown']]),
    displayReactions: [{ ...thumbs, count: 8, userIds: [OTHER, SELF] }],
    pending: ['addReaction'],
  });
  await waitFor(() => {
    const chip = control(rowOf('message 1'), '👍 8');
    expect(chip.getAttribute('aria-pressed')).toBe('true');
    expect(chip.getAttribute('aria-label')).toMatch(/saving|kaydediliyor/);
  });
  expect([...renders.keys()]).toEqual([message(1).id]);
});

test('edit in place and delete through the actions; pending shown until the state arrives', async () => {
  const chat = new FakeChat();
  chat.add(message(1, { senderId: SELF, body: 'eski metin' }), message(2));
  render(<Screen />, { wrapper: providers(chat) });
  await screen.findByText('eski metin');
  const user = userEvent.setup();

  await openMenu(user, rowOf('eski metin'));
  await user.click(await screen.findByRole('menuitem', { name: /^Edit$|^Düzenle$/ }));
  const editor = await screen.findByRole('textbox', { name: /Edit message|Mesajı düzenle/ });
  await user.clear(editor);
  await user.type(editor, 'yeni metin{Enter}');
  expect(chat.changes).toEqual([['edit', message(1).id, 'yeni metin']]);

  // The engine's layer: the new text with "saving" until its event arrives, "edited" after.
  patchView(chat, 1, { displayBody: 'yeni metin', pending: ['edit'] });
  await screen.findByText('yeni metin');
  expect(within(rowOf('yeni metin')).getByText(/^Saving$|^Kaydediliyor$/)).toBeDefined();
  // One phrase in one box for assistive technology (P20 (hc) 3): a screen reader or the tree
  // never splits it into ", Sent" on a line of its own.
  const savingPhrase = /^(Kaydediliyor, Gönderildi|Saving, Sent)$/;
  expect(spokenStatus('yeni metin', /^Saving$|^Kaydediliyor$/)).toMatch(savingPhrase);
  expect(within(rowOf('yeni metin')).getByText(savingPhrase)).toBeDefined();
  chat.viewPatches.delete(message(1).id);
  act(() => {
    chat.stored = chat.stored.map((m) =>
      m.seq === 1n ? { ...m, body: 'yeni metin', rev: 1n, editedAt: Date.now() } : m,
    );
    chat.patch({ messagesVersion: 99 });
  });
  await waitFor(() => {
    expect(within(rowOf('yeni metin')).queryByText(/^Saving$|^Kaydediliyor$/)).toBeNull();
  });
  expect(within(rowOf('yeni metin')).getByText(/^edited$|^düzenlendi$/)).toBeDefined();
  // Two words apart in one phrase to a screen reader (P20 (ha) 6, (hc) 3); the eye sees "edited"
  // and a check mark.
  const editedPhrase = /^(düzenlendi, Gönderildi|edited, Sent)$/;
  expect(spokenStatus('yeni metin', /^edited$|^düzenlendi$/)).toMatch(editedPhrase);
  expect(within(rowOf('yeni metin')).getByText(editedPhrase)).toBeDefined();

  // Delete asks first.
  await openMenu(user, rowOf('yeni metin'));
  await user.click(await screen.findByRole('menuitem', { name: /^Delete$|^Sil$/ }));
  const dialog = await screen.findByRole('dialog');
  expect(chat.changes).toHaveLength(1);
  await user.click(within(dialog).getByRole('button', { name: /^Delete$|^Sil$/ }));
  expect(chat.changes.at(-1)).toEqual(['delete', message(1).id, '']);
});

test('an edit in progress outlives its row: the list drawn anew, the message deleted; Cancel ends it', async () => {
  const chat = new FakeChat();
  chat.add(...Array.from({ length: 30 }, (_, index) => message(index + 1)));
  chat.add(message(31, { senderId: SELF, body: 'eski metin' }));
  const view = render(<Screen />, { wrapper: providers(chat) });
  await screen.findByText('eski metin');
  const user = userEvent.setup();
  await openMenu(user, rowOf('eski metin'));
  await user.click(await screen.findByRole('menuitem', { name: /^Edit$|^Düzenle$/ }));
  const name = /Edit message|Mesajı düzenle/;
  await user.type(await screen.findByRole('textbox', { name }), ' yarım');
  const row = screen.getByRole('textbox', { name }).closest('article');

  // A jump draws the list anew: every row is another one.
  view.rerender(<Screen targetSeq={3n} />);
  await waitFor(() => {
    expect(row?.isConnected).toBe(false);
    expect(screen.getByRole<HTMLTextAreaElement>('textbox', { name }).value).toBe(
      'eski metin yarım',
    );
  });
  // Its message removed by a moderator meanwhile: the row says so, the text stays to be copied.
  act(() => {
    chat.stored = chat.stored.map((m) =>
      m.seq === 31n ? { ...m, body: '', rev: 1n, deletedAt: T0, deletedByModerator: true } : m,
    );
    chat.patch({ messagesVersion: 99 });
  });
  const removed = await screen.findByText(/moderator|yönetici/i);
  const field = screen.getByRole<HTMLTextAreaElement>('textbox', { name });
  expect(field.value).toBe('eski metin yarım');
  expect(removed.closest('article')?.contains(field)).toBe(true);
  // A save could only be refused, and the text would go with it: neither Enter nor Save acts.
  await user.type(field, '{Enter}');
  const save = screen.getByRole<HTMLButtonElement>('button', { name: /^Save$|^Kaydet$/ });
  expect(save.disabled).toBe(true);
  expect(chat.changes).toEqual([]);
  expect(screen.getByRole<HTMLTextAreaElement>('textbox', { name }).value).toBe('eski metin yarım');
  const why = document.getElementById(field.getAttribute('aria-describedby') ?? '');
  expect(why?.textContent).toMatch(/cannot be saved|kaydedilemez/);

  await user.click(screen.getByRole('button', { name: /^Cancel$|^Vazgeç$/ }));
  expect(screen.queryByRole('textbox', { name })).toBeNull();
  // Drawn anew by a jump, not by taking the target away: the jump to 3 ends by itself once the
  // newest message was seen on screen (a timer), and then the list rightly stays as it is.
  view.rerender(<Screen targetSeq={5n} />);
  await waitFor(() => {
    expect(removed.isConnected).toBe(false);
    expect(screen.getByText(/moderator|yönetici/i)).toBeDefined();
  });
  // Any field, seen or not: the new list hides its rows at first, and what is hidden has no name.
  expect(screen.queryByRole('textbox', { hidden: true })).toBeNull();
});

test('a half-written edit comes back with its conversation, on its own message; not to another person', async () => {
  const chat = new FakeChat();
  chat.add(
    message(1, { senderId: SELF, body: 'ilk' }),
    message(2, { senderId: SELF, body: 'ikinci' }),
  );
  const name = /Edit message|Mesajı düzenle/;
  const user = userEvent.setup();
  const edit = async (body: string): Promise<HTMLElement> => {
    await openMenu(user, rowOf(body));
    await user.click(await screen.findByRole('menuitem', { name: /^Edit$|^Düzenle$/ }));
    return screen.findByRole('textbox', { name });
  };
  let view = render(<Screen />, { wrapper: providers(chat) });
  await screen.findByText('ilk');
  await user.type(await edit('ilk'), ' yarım');
  view.unmount();

  // Another person's session on this page: other drafts, the same conversation.
  // Any field, seen or not, here and below: a new list hides its rows at first.
  const other = new FakeChat();
  other.stored = chat.stored;
  other.patch({ messagesVersion: 1 });
  view = render(<Screen />, { wrapper: providers(other) });
  await screen.findByText('ilk');
  expect(screen.queryByRole('textbox', { hidden: true })).toBeNull();
  view.unmount();

  // Back: the field with its text, on its message; the focus is left where it was.
  view = render(<Screen />, { wrapper: providers(chat) });
  const back = await screen.findByRole<HTMLTextAreaElement>('textbox', { name });
  expect(back.value).toBe('ilk yarım');
  expect(back.closest('article')?.contains(screen.queryByText('ikinci'))).toBe(false);
  expect(document.activeElement).not.toBe(back);
  await user.type(back, '{Enter}');
  expect(chat.changes).toEqual([['edit', message(1).id, 'ilk yarım']]);

  // Ended by the save, by Escape, or never changed: nothing comes back.
  await user.type(await edit('ilk'), ' daha{Escape}');
  await edit('ikinci');
  view.unmount();
  view = render(<Screen />, { wrapper: providers(chat) });
  await screen.findByText('ikinci');
  expect(screen.queryByRole('textbox', { hidden: true })).toBeNull();

  // The person was removed from the conversation: the edit is not kept for a return.
  await user.type(await edit('ikinci'), ' yarım');
  act(() => {
    chat.drop(CONVERSATION);
  });
  await waitFor(() => {
    expect(screen.queryByRole('textbox', { name })).toBeNull();
  });
  view.unmount();
  act(() => {
    chat.patch({ messagesVersion: 7 });
  });
  render(<Screen />, { wrapper: providers(chat) });
  await screen.findByText('ikinci');
  expect(screen.queryByRole('textbox', { hidden: true })).toBeNull();
});

test('the delete question and "who reacted" outlive their row; a message already gone is not deleted', async () => {
  const chat = new FakeChat();
  chat.add(...Array.from({ length: 30 }, (_, index) => message(index + 1)));
  chat.add(
    message(31, {
      senderId: SELF,
      body: 'benim',
      reactions: [{ emoji: '👍', count: 1, userIds: [OTHER] }],
    }),
  );
  Object.assign(chat.client, {
    api: { reactionUsers: () => Promise.resolve({ userIds: [OTHER] }) },
  });
  let target = 1n;
  const view = render(<Screen />, { wrapper: providers(chat) });
  const user = userEvent.setup();
  /** Opens a dialog from the row's menu, then draws the list anew: its row is another one. */
  const ask = async (item: RegExp): Promise<HTMLElement> => {
    await screen.findByText('benim');
    await openMenu(user, rowOf('benim'));
    await user.click(await screen.findByRole('menuitem', { name: item }));
    await screen.findByRole('dialog');
    const row = rowOf('benim');
    target += 2n;
    view.rerender(<Screen targetSeq={target} />);
    await waitFor(() => {
      expect(row.isConnected).toBe(false);
    });
    return screen.getByRole('dialog');
  };

  const who = await ask(/reacted|Tepki verenleri/);
  expect(await within(who).findByText('Name 0b')).toBeDefined();
  // The summary goes on as the store holds it.
  patchView(chat, 31, { displayReactions: [{ emoji: '👍', count: 2, userIds: [OTHER, SELF] }] });
  await waitFor(() => {
    expect(control(who, '👍 2')).toBeDefined();
  });
  await user.keyboard('{Escape}');
  expect(screen.queryByRole('dialog')).toBeNull();
  // The menu's button went with its row: the focus goes to the list, not to the page.
  await waitFor(() => {
    expect(document.activeElement?.closest('[role="feed"]')).not.toBeNull();
  });

  const remove = { name: /^Delete$|^Sil$/ };
  const first = await ask(/^Delete$|^Sil$/);
  await user.click(within(first).getByRole('button', remove));
  await waitFor(() => {
    expect(chat.changes).toEqual([['delete', message(31).id, '']]);
  });
  expect(screen.queryByRole('dialog')).toBeNull();

  const second = await ask(/^Delete$|^Sil$/);
  act(() => {
    chat.stored = chat.stored.map((m) => (m.seq === 31n ? { ...m, body: '', deletedAt: T0 } : m));
    chat.patch({ messagesVersion: 99 });
  });
  await screen.findByText(/This message was deleted|Bu mesaj silindi/);
  await user.click(within(second).getByRole('button', remove));
  await waitFor(() => {
    expect(screen.queryByRole('dialog')).toBeNull();
  });
  await act(() => new Promise<void>((resolve) => setTimeout(resolve, 0)));
  expect(chat.changes).toHaveLength(1);
});

test('a row says whom it mentions: the user before everyone, everyone alone in its own words; an edit of another is one word', async () => {
  const chat = new FakeChat();
  chat.add(
    message(1, { body: 'herkese', mentions: { userIds: [], everyone: true } }),
    message(2, { body: 'ikisi', mentions: { userIds: [SELF], everyone: true } }),
    message(3, { body: 'yalnız ben', mentions: { userIds: [SELF], everyone: false } }),
    message(4, { body: 'kimse', editedAt: T0 }),
    message(5, { body: 'benimki', senderId: SELF, mentions: { userIds: [], everyone: true } }),
  );
  render(<Screen />, { wrapper: providers(chat) });
  await screen.findByText('benimki');
  const label = (text: string): string => {
    const id = rowOf(text).getAttribute('aria-labelledby') ?? '';
    return document.getElementById(id)?.textContent ?? '';
  };
  const you = /, (sizden bahsediyor|mentions you)$/;
  const everyone = /, (herkese sesleniyor|mentions everyone)$/;
  expect(label('herkese')).toMatch(everyone);
  expect(label('ikisi')).toMatch(you);
  expect(label('yalnız ben')).toMatch(you);
  for (const text of ['kimse', 'benimki']) {
    expect(label(text)).not.toMatch(you);
    expect(label(text)).not.toMatch(everyone);
  }
  // Another person's edited message: the word once, nothing hidden beside it.
  expect(spokenStatus('kimse', /^edited$|^düzenlendi$/)).toMatch(/^(düzenlendi|edited)$/);
});

test('a refused change is told once near its message and announced; the row is at its server state', async () => {
  const chat = new FakeChat();
  chat.add(message(1, { senderId: SELF, body: 'benim' }), message(2));
  render(<Screen />, { wrapper: providers(chat) });
  await screen.findByText('benim');
  act(() => {
    chat.events.emit('operationFailed', {
      kind: 'edit',
      conversationId: CONVERSATION,
      messageId: message(1).id,
      code: 'ERROR_CODE_FORBIDDEN',
    });
  });
  const note = await within(rowOf('benim')).findByText(
    /edit was not saved|Düzenleme kaydedilemedi/,
  );
  expect(note).toBeDefined();
  expect(within(rowOf('message 2')).queryByText(/not saved|kaydedilemedi/)).toBeNull();
  await waitFor(() => {
    expect(document.querySelector('[data-announcer="assertive"]')?.textContent).toMatch(
      /edit was not saved|Düzenleme kaydedilemedi/,
    );
  });
  const user = userEvent.setup();
  await user.click(labelled(rowOf('benim'), 'Dismiss') ?? control(rowOf('benim'), 'Kapat'));
  expect(within(rowOf('benim')).queryByText(/not saved|kaydedilemedi/)).toBeNull();
});

test("a channel moderator removes another person's message; a member may not; a root opens its thread", async () => {
  const chat = new FakeChat();
  chat.patch({ type: 'channel', role: 'admin' });
  chat.add(message(1, { body: 'başkasının' }));
  chat.viewPatches.set(message(1).id, { thread: { replyCount: 2, lastReplySeq: 3n } });
  const opened: string[] = [];
  render(<Screen opened={(id) => opened.push(id)} />, { wrapper: providers(chat) });
  await screen.findByText('başkasının');
  const user = userEvent.setup();
  await user.click(buttonWith(rowOf('başkasının'), /2 replies|2 yanıt/));
  expect(opened).toEqual([message(1).id]);

  await openMenu(user, rowOf('başkasının'));
  expect(await screen.findByRole('menuitem', { name: /moderator|Yönetici/ })).toBeDefined();
  expect(screen.queryByRole('menuitem', { name: /^Edit$|^Düzenle$/ })).toBeNull();
  await user.keyboard('{Escape}');

  act(() => {
    chat.patch({ role: 'member' });
  });
  await openMenu(user, rowOf('başkasının'));
  await screen.findByRole('menuitem', { name: /link|bağlantı/ });
  expect(screen.queryByRole('menuitem', { name: /moderator|Yönetici/ })).toBeNull();
  await user.keyboard('{Escape}');

  const replyAction = { name: /^(Reply in thread|Yanıt dizisinde yanıtla)$/, hidden: true };
  expect(within(rowOf('başkasının')).getByRole('button', replyAction)).toBeDefined();

  // An archived channel refuses every delete over the wire: the moderator is not offered one.
  act(() => {
    chat.patch({ role: 'admin', archived: true });
  });
  await openMenu(user, rowOf('başkasının'));
  await screen.findByRole('menuitem', { name: /link|bağlantı/ });
  expect(screen.queryByRole('menuitem', { name: /moderator|Yönetici/ })).toBeNull();
  await user.keyboard('{Escape}');
  // Nor a reply (refused like any send); the thread stays open to read through its summary.
  expect(within(rowOf('başkasının')).queryByRole('button', replyAction)).toBeNull();
  await user.click(buttonWith(rowOf('başkasının'), /2 replies|2 yanıt/));
  expect(opened).toEqual([message(1).id, message(1).id]);
});

test('below feature level 3: no M3 action, reactions shown but not pressable', async () => {
  const chat = new FakeChat();
  chat.publish({ featureLevel: 2 });
  chat.add(
    message(1, { senderId: SELF, reactions: [{ emoji: '👍', count: 1, userIds: [OTHER] }] }),
  );
  render(<Screen />, { wrapper: providers(chat) });
  await screen.findByText('message 1');
  expect(rowOf('message 1').querySelector('button[aria-label^="👍"]')).toBeNull();
  expect(labelled(rowOf('message 1'), '👍 1')).not.toBeNull();
  const user = userEvent.setup();
  await openMenu(user, rowOf('message 1'));
  await screen.findByRole('menuitem', { name: /^Delete$|^Sil$/ });
  expect(screen.queryByRole('menuitem', { name: /^Edit$|^Düzenle$/ })).toBeNull();
  expect(
    within(rowOf('message 1')).queryByRole('button', { name: /reaction|Tepki/, hidden: true }),
  ).toBeNull();
  expect(
    within(rowOf('message 1')).queryByRole('button', { name: /thread|dizisinde/, hidden: true }),
  ).toBeNull();
});

test('a message link names the conversation and the message and opens through the jump route', () => {
  const link = formatMessageLink('https://yanki.corp.example', {
    conversationId: CONVERSATION,
    messageId: message(7).id,
    seq: 7n,
  });
  expect(link).toBe(
    `https://yanki.corp.example/chat/${CONVERSATION}?seq=7&message=${message(7).id}`,
  );
  expect(parseMessageLink(` ${link} `)).toEqual({
    conversationId: CONVERSATION,
    messageId: message(7).id,
    seq: 7n,
  });
  expect(parseMessageLink('https://yanki.corp.example/chat/x?seq=7')).toBeUndefined();
  // A reply's link names its thread too: the route opens the panel, which marks the reply.
  const reply = formatMessageLink('https://yanki.corp.example', {
    conversationId: CONVERSATION,
    messageId: message(8).id,
    seq: 8n,
    parentId: message(7).id,
  });
  expect(new URL(reply).searchParams.get('thread')).toBe(message(7).id);
  expect(parseMessageLink(reply)?.messageId).toBe(message(8).id);
  // The one reader is strict (the admin panel uses it too): two ids in loose text are no link.
  expect(parseMessageLink(`${CONVERSATION} ${message(7).id}`)).toBeUndefined();
});
