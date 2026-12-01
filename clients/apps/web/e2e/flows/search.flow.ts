// Flow B7 (flows.md): a word written with Turkish letters is found typed without them; the result
// opens the conversation at the message (`?seq=`); someone outside the conversation finds nothing.
// The snippet shows the message without its format marks, the highlight on the word.
import type { Page } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import { messageRows, send, serverHistory, startDirectChat, textsOf, timeline } from './chat.ts';
import { PEOPLE_B } from './people.ts';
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
