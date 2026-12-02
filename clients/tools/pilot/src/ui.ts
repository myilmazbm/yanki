// What a person does in the app, by role and accessible name in the app's own words (the
// catalogs through the end-to-end flows' `text.ts`): the same handles the flows use
// (clients/apps/web/e2e/flows/chat.ts, teams.ts), written for playwright-core without the test
// runner's `expect`. Every step is an input a person makes: a click, a key, typed text.
import type { Locator, Page } from 'playwright-core';
import type { Texts } from '../../../apps/web/e2e/flows/text.ts';
import type { StateWords } from './match.ts';

export const STEP_MS = 20_000;

export async function visible(locator: Locator, timeout = STEP_MS): Promise<void> {
  await locator.waitFor({ state: 'visible', timeout });
}

export async function gone(locator: Locator, timeout = STEP_MS): Promise<void> {
  await locator.waitFor({ state: 'hidden', timeout });
}

export async function isShown(locator: Locator): Promise<boolean> {
  return locator
    .first()
    .isVisible()
    .catch(() => false);
}

export function chatList(page: Page, t: Texts): Locator {
  return page.getByRole('list', { name: t.sidebar('listLabel') });
}

export function timeline(page: Page, t: Texts): Locator {
  return page.getByRole('feed', { name: t.timeline('timelineLabel') });
}

export function messageRows(page: Page, t: Texts, body: string): Locator {
  return timeline(page, t).getByRole('article', { description: body });
}

export function composer(page: Page, t: Texts): Locator {
  return page.getByRole('textbox', { name: t.composer('fieldLabel') });
}

export function threadPane(page: Page, t: Texts): Locator {
  return page.getByRole('complementary', { name: t.shell('threadPane') });
}

/** The words a message row shows while an own send, edit or delete waits, or when a send failed. */
export function stateWords(t: Texts): StateWords {
  return {
    onItsWay: [t.timeline('pending'), t.timeline('saving'), t.timeline('deleting')],
    queued: [
      t.timeline('pendingOffline'),
      t.timeline('savingOffline'),
      t.timeline('deletingOffline'),
    ],
    failed: t.timeline('failed'),
  };
}

export function openConversationId(page: Page): string | null {
  return /\/chat\/([0-9a-f-]{36})/.exec(page.url())?.[1] ?? null;
}

/** A rail entry (Chat, Teams, Activity, Search, Settings). */
export async function rail(
  page: Page,
  t: Texts,
  entry: 'navChat' | 'navTeams' | 'navActivity' | 'navSearch' | 'navSettings',
): Promise<void> {
  await page.getByRole('link', { name: t.shell(entry), exact: true }).click();
}

/**
 * Types like a person (a key at a time, a little faster for long texts). The step's time grows
 * with the text: the library's own 30 s would cut a long text in the middle.
 */
export async function typeInto(field: Locator, text: string): Promise<void> {
  const delay = text.length > 60 ? 8 : 35;
  await field.pressSequentially(text, { delay, timeout: STEP_MS + text.length * (delay + 40) });
}

/** Writes `body` in the open conversation and sends it with Enter; the row shows up. */
export async function send(page: Page, t: Texts, body: string): Promise<void> {
  const field = composer(page, t);
  await visible(field);
  await field.click();
  await typeInto(field, body);
  await field.press('Enter');
  await messageRows(page, t, body).first().waitFor({ state: 'attached', timeout: STEP_MS });
}

/** The links of the chat list (the Chat section must be open). */
export async function listNames(page: Page, t: Texts): Promise<string[]> {
  const list = chatList(page, t);
  if (!(await isShown(list))) return [];
  return list
    .getByRole('link')
    .evaluateAll((links) =>
      links.map((link) => (link.getAttribute('aria-label') ?? link.textContent).trim()),
    );
}

/** Opens the `index`-th conversation of the chat list; its writing field is ready. */
export async function openListEntry(page: Page, t: Texts, index: number): Promise<void> {
  await chatList(page, t).getByRole('link').nth(index).click();
  await visible(composer(page, t));
}

/** A person the people search did not offer: what was typed and what the search said. */
export class PersonNotOffered extends Error {
  constructor(
    readonly person: string,
    readonly says: string,
  ) {
    super(`nobody named ${person} is offered`);
  }
}

/**
 * Types `name` into a people search and picks the person it offers. With `offerMs`, a person not
 * offered within that time is a `PersonNotOffered` (with the search's own words, "Kimse
 * bulunamadı."), not a wait for the step's whole time.
 */
async function pickPerson(
  scope: Locator,
  field: Locator,
  results: Locator,
  name: string,
  offerMs: number | undefined,
): Promise<void> {
  await field.fill('');
  await typeInto(field, name);
  const option = results.getByRole('option', { name });
  if (offerMs === undefined) {
    await option.click();
    return;
  }
  const offered = await option
    .first()
    .waitFor({ state: 'visible', timeout: offerMs })
    .then(
      () => true,
      () => false,
    );
  if (!offered) {
    const says = (
      await scope
        .getByRole('status')
        .allInnerTexts()
        .catch(() => [] as string[])
    )
      .map((text) => text.replace(/\s+/g, ' ').trim())
      .filter((text) => text !== '')
      .join(' ');
    throw new PersonNotOffered(name, says);
  }
  await option.first().click();
}

/** "New chat": one person → a direct chat; more → a group named `groupName`. */
export async function startChat(
  page: Page,
  t: Texts,
  people: readonly string[],
  groupName?: string,
  offerMs?: number,
): Promise<void> {
  await rail(page, t, 'navChat');
  await page.getByRole('button', { name: t.sidebar('newChat') }).click();
  const search = page.getByRole('combobox', { name: t.people('searchLabel') });
  const results = page.getByRole('listbox', { name: t.people('results') });
  for (const name of people)
    await pickPerson(
      page.getByRole('region', { name: t.people('title') }),
      search,
      results,
      name,
      offerMs,
    );
  if (people.length > 1 && groupName !== undefined) {
    const field = page.getByRole('textbox', { name: t.people('groupName') });
    await field.fill('');
    await typeInto(field, groupName);
    await page.getByRole('button', { name: t.people('createGroup') }).click();
  } else {
    await page.getByRole('button', { name: t.people('startChat') }).click();
  }
  await page.waitForURL(/\/chat\/[0-9a-f-]{36}/, { timeout: STEP_MS });
  await visible(composer(page, t));
}

/** The pointer over a row shows its actions (the mouse user's way). */
export async function rowActions(row: Locator, t: Texts): Promise<Locator> {
  await row.scrollIntoViewIfNeeded();
  await row.hover();
  const actions = row.getByRole('group', { name: t.actions('actionsLabel') });
  await visible(actions, 5_000);
  return actions;
}

export async function rowMenu(page: Page, row: Locator, t: Texts, item: string): Promise<void> {
  const actions = await rowActions(row, t);
  await actions.getByRole('button', { name: t.actions('moreActions') }).click();
  await page.getByRole('menuitem', { name: item }).click();
}

export async function openTeamsSection(page: Page, t: Texts): Promise<void> {
  await rail(page, t, 'navTeams');
  await visible(page.getByRole('heading', { name: t.teams('sectionTitle') }));
}

export async function createTeam(page: Page, t: Texts, name: string, description: string) {
  await openTeamsSection(page, t);
  await page.getByRole('button', { name: t.teams('createTeam') }).click();
  const dialog = page.getByRole('dialog', { name: t.teams('createTeamTitle') });
  await typeInto(dialog.getByRole('textbox', { name: t.teams('teamName') }), name);
  await typeInto(dialog.getByRole('textbox', { name: t.teams('teamDescription') }), description);
  await dialog.getByRole('button', { name: t.teams('create') }).click();
  await gone(dialog);
  await page.waitForURL(/\/teams\/[0-9a-f-]{36}/, { timeout: STEP_MS });
  await visible(page.getByRole('heading', { name, level: 1 }));
}

export async function teamTab(page: Page, t: Texts, tab: 'tabChannels' | 'tabMembers') {
  await page
    .getByRole('navigation', { name: t.teams('teamViews') })
    .getByRole('link', { name: t.teams(tab) })
    .click();
}

/** Picks people by name in an "add people" dialog and adds them. */
export async function addPeople(
  dialog: Locator,
  t: Texts,
  names: readonly string[],
  offerMs?: number,
) {
  const field = dialog.getByRole('combobox', { name: t.teams('findPeople') });
  for (const name of names) await pickPerson(dialog, field, dialog, name, offerMs);
  await dialog.getByRole('button', { name: t.teams('add') }).click();
  await gone(dialog);
}

export function addTeamMembersDialog(page: Page, t: Texts, team: string): Locator {
  return page.getByRole('dialog', { name: t.teams('addTeamMembersTitle', { name: team }) });
}

export async function addToTeam(
  page: Page,
  t: Texts,
  team: string,
  names: readonly string[],
  offerMs?: number,
) {
  await teamTab(page, t, 'tabMembers');
  await page.getByRole('button', { name: t.teams('addMembers') }).click();
  await addPeople(addTeamMembersDialog(page, t, team), t, names, offerMs);
}

export async function createChannel(
  page: Page,
  t: Texts,
  channel: { name: string; topic: string; visibility: 'public' | 'private' },
): Promise<void> {
  await teamTab(page, t, 'tabChannels');
  await page.getByRole('button', { name: t.teams('createChannel') }).click();
  const dialog = page.getByRole('dialog', { name: t.teams('createChannelTitle') });
  await typeInto(dialog.getByRole('textbox', { name: t.teams('channelName') }), channel.name);
  await typeInto(dialog.getByRole('textbox', { name: t.teams('channelTopic') }), channel.topic);
  await dialog.getByRole('radio', { name: t.teams(channel.visibility) }).check();
  await dialog.getByRole('button', { name: t.teams('create') }).click();
  await page.waitForURL(/\/teams\/channel\/[0-9a-f-]{36}/, { timeout: STEP_MS });
  await visible(composer(page, t));
}

export async function openTeam(page: Page, t: Texts, team: string): Promise<void> {
  await openTeamsSection(page, t);
  await page
    .getByRole('list', { name: t.teams('teamsList') })
    .getByRole('link', { name: team, exact: true })
    .click();
  await visible(page.getByRole('heading', { name: team, level: 1 }));
}

/** The Search section, a search for `words`; resolves when results or "no results" show. */
export async function search(page: Page, t: Texts, words: string): Promise<Locator> {
  await rail(page, t, 'navSearch');
  const field = page.getByRole('searchbox', { name: t.search('fieldLabel') });
  await visible(field);
  await field.fill('');
  await typeInto(field, words);
  await field.press('Enter');
  const results = page.getByRole('region', { name: t.search('resultsLabel') });
  await visible(results);
  return results;
}
