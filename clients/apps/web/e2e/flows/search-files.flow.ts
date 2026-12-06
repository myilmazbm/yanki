// Flow F4 (flows.md, m4-search-files): a file sent without a caption is found by a word of its
// name; the result row says the file as the file line does, the matched word marked, instead of
// the "no text" line; `has:file` typed alone finds it and leaves the text message out; the row
// opens the conversation at the message. Product node (no verdict needed: search shows no state).
import type { Page } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import { composer, messageRows, send, startDirectChat, textsOf } from './chat.ts';
import { bytes, chooseFiles, newestMessage } from './files.ts';
import { PEOPLE_SEARCH_FILES } from './people.ts';
import type { Texts } from './text.ts';

async function search(page: Page, t: Texts, words: string): Promise<void> {
  await page.getByRole('link', { name: t.shell('navSearch'), exact: true }).click();
  const field = page.getByRole('searchbox', { name: t.search('fieldLabel') });
  await field.fill('');
  await field.fill(words);
}

test('search: a file is found by a word of its name and the row shows it', async ({ person }) => {
  const [first, second] = PEOPLE_SEARCH_FILES.byName;
  const ada = await person(first);
  const bora = await person(second);
  const t = textsOf(ada);
  const conversationId = await startDirectChat(ada.page, t, bora.displayName);

  await send(ada.page, t, 'bütçe dosyası geliyor');
  await chooseFiles(ada.page, t, [bytes('Bütçe_2027.taslak.xlsx', 2048)]);
  await expect(
    ada.page
      .getByRole('region', { name: t.files('trayLabel') })
      .getByText('Bütçe_2027.taslak.xlsx'),
  ).toBeVisible();
  await composer(ada.page, t).press('Enter');
  await expect
    .poll(async () => (await newestMessage(ada.api, conversationId))?.attachments?.length)
    .toBe(1);

  // Found once the search role has indexed it.
  const results = bora.page.getByRole('region', { name: t.search('resultsLabel') });
  const fileName = t.text('fileOne', { name: 'Bütçe_2027.taslak.xlsx' });
  const hit = results.getByRole('link').filter({ hasText: fileName });
  await expect(async () => {
    await search(bora.page, t, 'taslak');
    await expect(hit).toBeVisible({ timeout: 2_000 });
  }).toPass({ timeout: 30_000 });
  await expect(hit.locator('mark')).toHaveText('taslak');
  await expect(hit.getByText(t.search('noText'))).toHaveCount(0);
  await expect(results.getByRole('link')).toHaveCount(1);

  // The filter typed alone: the file message, not the text message before it.
  await search(bora.page, t, 'has:file');
  await expect(hit.locator('mark')).toHaveCount(0); // the new results: nothing typed to mark
  await expect(hit).toBeVisible();
  await expect(results.getByRole('link')).toHaveCount(1);

  await hit.click();
  await expect(bora.page).toHaveURL(new RegExp(`/chat/${conversationId}`));
  await expect(messageRows(bora.page, t, 'bütçe dosyası geliyor')).toBeVisible();
});
