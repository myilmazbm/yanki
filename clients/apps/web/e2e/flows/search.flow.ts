// Flow B7 (flows.md): a word written with Turkish letters is found typed without them; the result
// opens the conversation at the message (`?seq=`); someone outside the conversation finds nothing.
// The snippet shows the message without its format marks, the highlight on the word.
import type { Page } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import {
  messageRows,
  rowActions,
  send,
  serverHistory,
  startDirectChat,
  textsOf,
  timeline,
} from './chat.ts';
import { PEOPLE_B, PEOPLE_N } from './people.ts';
import type { Texts } from './text.ts';

/** The rail's Search entry, then a search for `words`. */
async function search(page: Page, t: Texts, words: string): Promise<void> {
  await page.getByRole('link', { name: t.shell('navSearch'), exact: true }).click();
  await expect(page.getByText(t.search('unavailable'))).toHaveCount(0);
  const field = page.getByRole('searchbox', { name: t.search('fieldLabel') });
  await field.fill('');
  await field.fill(words);
}

test('search: found without Turkish letters, opens at the message, closed to outsiders', async ({
  person,
}) => {
  const [adaOrdinal, canOrdinal, danOrdinal] = PEOPLE_B.search;
  const ada = await person(adaOrdinal);
  const can = await person(canOrdinal);
  const dan = await person(danOrdinal);
  const t = textsOf(ada);

  const conversationId = await startDirectChat(ada.page, t, can.displayName);
  await send(ada.page, t, 'Merhaba');
  await send(ada.page, t, 'Yarınki **görüşme** notları hazır.');
  await send(ada.page, t, 'Sonra konuşuruz.');
  await expect.poll(async () => (await serverHistory(ada.api, conversationId)).length).toBe(3);
  const target = (await serverHistory(ada.api, conversationId)).find(
    (message) => message.body === 'Yarınki **görüşme** notları hazır.',
  );
  if (target === undefined) throw new Error('message not stored');

  // Found once the search role has indexed it: the person searches again until it shows.
  const results = ada.page.getByRole('region', { name: t.search('resultsLabel') });
  const hit = results.getByRole('link').filter({ hasText: 'notları hazır' });
  await expect(async () => {
    await search(ada.page, t, 'gorusme');
    await expect(hit).toBeVisible({ timeout: 2_000 });
  }).toPass({ timeout: 30_000 });
  await expect(hit.locator('mark')).toHaveText('görüşme');
  await expect(hit).toContainText('Yarınki görüşme notları hazır.');
  await expect(results.getByRole('link')).toHaveCount(1);

  await hit.click();
  await expect(ada.page).toHaveURL(new RegExp(`/chat/${conversationId}`));
  expect(decodeURIComponent(new URL(ada.page.url()).search)).toContain(`seq="${target.seq}"`);
  await expect(messageRows(ada.page, t, 'Yarınki görüşme notları hazır.')).toBeVisible();
  // The jumped-to message is marked, and only it: the row carries the selection colour (the mark
  // has no other form on the row). The "showing the message" notice ends at once here: the whole
  // short conversation is in view, so the jump has reached the newest message (by design).
  await expect(messageRows(ada.page, t, 'Yarınki görüşme notları hazır.')).toHaveClass(
    /\bbg-selected\b/,
  );
  await expect(timeline(ada.page, t).locator('article.bg-selected')).toHaveCount(1);
  // Not by colour alone (P20 (gb)): the row is the current one and says so in its name.
  await expect(messageRows(ada.page, t, 'Yarınki görüşme notları hazır.')).toHaveAttribute(
    'aria-current',
    'true',
  );

  // Dan is in no conversation with it: nothing, although the index has it.
  await search(dan.page, t, 'gorusme');
  await expect(
    dan.page
      .getByRole('region', { name: t.search('resultsLabel') })
      .getByText(t.search('noResultsTitle')),
  ).toBeVisible();
  await expect(
    dan.page.getByRole('region', { name: t.search('resultsLabel') }).getByRole('link'),
  ).toHaveCount(0);
});

test('search: a hit in a reply on an old page of its thread opens the thread with the reply marked', async ({
  person,
}) => {
  const [adaOrdinal, canOrdinal] = PEOPLE_N.replyHit;
  const ada = await person(adaOrdinal);
  const can = await person(canOrdinal);
  const t = textsOf(ada);

  // A root with 60 replies, the hit in the second: the thread's newest page (50) leaves it out.
  const conversationId = await startDirectChat(ada.page, t, can.displayName);
  await send(ada.page, t, 'Sevkiyat konusu');
  const actions = await rowActions(ada.page, t, 'Sevkiyat konusu');
  await actions.getByRole('button', { name: t.actions('replyInThread') }).click();
  const field = ada.page
    .getByRole('complementary', { name: t.shell('threadPane') })
    .getByRole('textbox', { name: t.composer('replyLabel') });
  for (let index = 1; index <= 60; index += 1) {
    await field.fill(index === 2 ? 'Palet sayımı tamamlandı' : `yanıt ${String(index)}`);
    await field.press('Enter');
  }
  await expect
    .poll(async () => (await serverHistory(ada.api, conversationId)).length, { timeout: 30_000 })
    .toBe(61);
  const rootId = (await serverHistory(ada.api, conversationId)).find(
    (message) => message.body === 'Sevkiyat konusu',
  )?.id;
  if (rootId === undefined) throw new Error('root not stored');

  const results = ada.page.getByRole('region', { name: t.search('resultsLabel') });
  const hit = results.getByRole('link').filter({ hasText: 'tamamlandı' });
  await expect(async () => {
    await search(ada.page, t, 'palet sayimi');
    await expect(hit).toBeVisible({ timeout: 2_000 });
  }).toPass({ timeout: 30_000 });
  await hit.click();

  // The thread opens beside the conversation; the reply is on the screen, marked, and focused.
  await expect(ada.page).toHaveURL(new RegExp(`[?&]thread=${rootId}`));
  const pane = ada.page.getByRole('complementary', { name: t.shell('threadPane') });
  const reply = pane.getByRole('article', { description: 'Palet sayımı tamamlandı' });
  await expect(reply).toBeInViewport();
  await expect(reply).toHaveAttribute('aria-current', 'true');
  await expect(reply).toHaveAccessibleName(new RegExp(t.timeline('jumpTarget')));
  await expect(reply).toBeFocused();
});
