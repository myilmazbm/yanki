// Flow 12 (flows.md): the browser's language is English and the system theme dark: the app
// follows both with no Turkish text left on the screens, and the settings change and keep them.
import type { Page } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import { messageRows, openFromList, send, startDirectChat, textsOf } from './chat.ts';
import { PEOPLE } from './people.ts';
import { texts, turkishOnlyPhrases } from './text.ts';

/** Relative luminance (0 black, 1 white) of the colour behind the main content. */
function canvasLuminance(page: Page): Promise<number> {
  return page.evaluate(() => {
    let element: Element | null = document.querySelector('main');
    let colour = 'rgba(0, 0, 0, 0)';
    while (element !== null) {
      colour = getComputedStyle(element).backgroundColor;
      if (!/rgba\(.*,\s*0\)$/.test(colour) && colour !== 'transparent') break;
      element = element.parentElement;
    }
    const [r = 0, g = 0, b = 0] = (colour.match(/[\d.]+/g) ?? []).map(Number);
    const linear = (c: number) => {
      const s = c / 255;
      return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
    };
    return 0.2126 * linear(r) + 0.7152 * linear(g) + 0.0722 * linear(b);
  });
}

/** Turkish phrases of the catalogs found on the page (text and labels). */
function turkishOnScreen(page: Page, phrases: readonly string[]): Promise<string[]> {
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

test('English and the dark theme from the browser, changed and kept in the settings', async ({
  pair,
}) => {
  const [ada, can] = await pair(PEOPLE.englishDark, { locale: 'en', colorScheme: 'dark' });
  const t = textsOf(ada);
  const phrases = turkishOnlyPhrases();
  const { page } = ada;

  await expect(page.locator('html')).toHaveAttribute('lang', 'en');
  await expect(page.getByRole('heading', { name: t.sidebar('listTitle') })).toBeVisible();
  expect(await canvasLuminance(page)).toBeLessThan(0.2);

  await startDirectChat(page, t, can.displayName);
  await send(page, t, 'Hello from the dark side');
  await openFromList(can.page, t, ada.displayName);
  await send(can.page, t, 'Hi, all in English here');
  await expect(messageRows(page, t, 'Hi, all in English here')).toBeVisible();
  expect(await turkishOnScreen(page, phrases)).toEqual([]);
  expect(await turkishOnScreen(can.page, phrases)).toEqual([]);

  // Settings: no Turkish there either; then light and Turkish, kept over a reload.
  await page.getByRole('link', { name: t.shell('navSettings') }).click();
  await expect(page.getByRole('heading', { name: t.settings('title') })).toBeVisible();
  expect(await turkishOnScreen(page, phrases)).toEqual([]);
  await page.getByRole('radio', { name: t.settings('themeLight') }).check();
  await page.getByRole('radio', { name: t.settings('languageTr') }).check();
  const tr = texts('tr');
  await expect(page.getByRole('heading', { name: tr.settings('title') })).toBeVisible();
  await expect(page.locator('html')).toHaveAttribute('lang', 'tr');
  await page.reload();
  await expect(page.getByRole('heading', { name: tr.settings('title') })).toBeVisible();
  expect(await canvasLuminance(page)).toBeGreaterThan(0.6);
});
