// What a person does in the Chat section, by role and accessible name, and what the server holds.
import type { Locator, Page } from '@playwright/test';
import { expect } from './fixtures.ts';
import type { Person, ServerView } from './fixtures.ts';
import type { Texts } from './text.ts';
import { texts } from './text.ts';

export function textsOf(person: Person): Texts {
  return texts(person.locale);
}

/** The conversation list of the Chat section. */
export function chatList(page: Page, t: Texts): Locator {
  return page.getByRole('list', { name: t.sidebar('listLabel') });
}

/** The open conversation's messages (the timeline feed). */
export function timeline(page: Page, t: Texts): Locator {
  return page.getByRole('feed', { name: t.timeline('timelineLabel') });
}

/**
 * Rows of the open conversation whose description (the body, then its state line: sending, sent,
 * edited) contains `body`. Flows use bodies no other body of the conversation contains.
 */
export function messageRows(page: Page, t: Texts, body: string): Locator {
  return timeline(page, t).getByRole('article', { description: body });
}

/** The bodies of the open conversation's rows as drawn, top to bottom (state lines left out). */
export async function shownBodies(page: Page, t: Texts): Promise<string[]> {
  return timeline(page, t)
    .getByRole('article')
    .evaluateAll((rows) =>
      rows.map((row) => {
        const description = document.getElementById(row.getAttribute('aria-describedby') ?? '');
        return (description?.firstElementChild?.textContent ?? '').trim();
      }),
    );
}

export function composer(page: Page, t: Texts): Locator {
  return page.getByRole('textbox', { name: t.composer('fieldLabel') });
}

/** Types `body` into the writing field of the open conversation and sends it with Enter. */
export async function send(page: Page, t: Texts, body: string): Promise<void> {
  const field = composer(page, t);
  await field.fill(body);
  await field.press('Enter');
  await expect(field).toHaveValue('');
}

/** The id of the conversation open in `page` (`/chat/<id>`). */
export function openConversationId(page: Page): string {
  const match = /\/chat\/([0-9a-f-]{36})/.exec(page.url());
  if (match?.[1] === undefined) throw new Error(`no conversation open at ${page.url()}`);
  return match[1];
}

/** "New chat": finds `peer` by name and starts a direct conversation; returns its id. */
export async function startDirectChat(page: Page, t: Texts, peer: string): Promise<string> {
  await page.getByRole('button', { name: t.sidebar('newChat') }).click();
  await page.getByRole('combobox', { name: t.people('searchLabel') }).fill(peer);
  await page
    .getByRole('listbox', { name: t.people('results') })
    .getByRole('option', { name: peer })
    .click();
  await page.getByRole('button', { name: t.people('startChat') }).click();
  await expect(page).toHaveURL(/\/chat\/[0-9a-f-]{36}/);
  await expect(composer(page, t)).toBeEnabled();
  return openConversationId(page);
}

/** Opens a conversation from the list by its name (a link whose name starts with it). */
export async function openFromList(page: Page, t: Texts, name: string): Promise<void> {
  await chatList(page, t).getByRole('link', { name }).click();
  await expect(composer(page, t)).toBeEnabled();
}

export interface StoredMessage {
  readonly id: string;
  readonly seq: string;
  readonly senderId: string;
  readonly clientMsgId?: string;
  readonly body?: string;
  readonly deletedAt?: string;
  readonly parentId?: string;
  readonly deletedByModerator?: boolean;
  readonly editedAt?: string;
}

/** Every message the server holds in the conversation, oldest first (pages of 100). */
export async function serverHistory(
  api: ServerView,
  conversationId: string,
): Promise<StoredMessage[]> {
  const all: StoredMessage[] = [];
  let after = '0';
  for (;;) {
    const page = await api.get<{ messages: StoredMessage[]; hasMore: boolean }>(
      `/api/v1/conversations/${conversationId}/messages?afterSeq=${after}&limit=100`,
    );
    all.push(...page.messages);
    const last = page.messages.at(-1);
    if (!page.hasMore || last === undefined) return all;
    after = last.seq;
  }
}

/** Seqs of a history are 1..n without a gap (nothing lost, nothing twice). */
export function expectGapless(history: readonly StoredMessage[]): void {
  expect(history.map((message) => Number(message.seq))).toEqual(
    history.map((_, index) => index + 1),
  );
}

/** The local chat databases of the browser profile (`yanki-chat-<user id>`). */
export async function localChatDatabases(page: Page): Promise<string[]> {
  const names = await page.evaluate(async () =>
    (await indexedDB.databases()).map((database) => database.name ?? ''),
  );
  return names.filter((name) => name.startsWith('yanki-chat-'));
}

/** The account menu's "Sign out". */
export async function signOut(page: Page, t: Texts, displayName: string): Promise<void> {
  await page.getByRole('button', { name: t.shell('account', { name: displayName }) }).click();
  await page.getByRole('menuitem', { name: t.shell('signOut') }).click();
}

/** Turkish phrases of the catalogs found on the page (text and labels). */
export function turkishOnScreen(page: Page, phrases: readonly string[]): Promise<string[]> {
  return page.evaluate((list) => {
    const labels = [...document.querySelectorAll('[aria-label],[placeholder],[title]')].map(
      (element) =>
        ['aria-label', 'placeholder', 'title']
          .map((name) => element.getAttribute(name) ?? '')
          .join('\n'),
    );
    const shown = `${document.body.innerText}\n${labels.join('\n')}`;
    return list.filter((phrase) => shown.includes(phrase));
  }, phrases);
}

/**
 * The action group of the row whose body contains `body`, shown the way a mouse user shows it: the
 * pointer over the row.
 */
export async function rowActions(page: Page, t: Texts, body: string): Promise<Locator> {
  const row = messageRows(page, t, body);
  await row.hover();
  const actions = row.getByRole('group', { name: t.timeline('actionsLabel') });
  await expect(actions).toBeVisible();
  return actions;
}

/** Opens a row's "more actions" menu with the mouse and picks `item`. */
export async function rowMenu(page: Page, t: Texts, body: string, item: string): Promise<void> {
  const actions = await rowActions(page, t, body);
  await actions.getByRole('button', { name: t.timeline('moreActions') }).click();
  await page.getByRole('menuitem', { name: item }).click();
}

/** Opens a conversation by its address (a channel made through the API). */
export async function openConversation(page: Page, t: Texts, conversationId: string) {
  await page.goto(`/chat/${conversationId}`);
  await expect(composer(page, t)).toBeEnabled();
}
