// Flows 11 and 12 (flows.md): one person uses the keyboard only: the skip link, the list's arrow
// keys, the writing field and sending; and "go to a chat" (Ctrl+K, and Ctrl+G from the writing
// field). The other person uses the mouse.
import type { Locator, Page } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import { composer, messageRows, send, startDirectChat, textsOf } from './chat.ts';
import { PEOPLE } from './people.ts';

/**
 * Presses `key` (Tab or Shift+Tab) until the focus is on `target` or inside it; fails after
 * `most` presses.
 */
async function moveFocusTo(
  page: Page,
  target: Locator,
  key: 'Tab' | 'Shift+Tab' = 'Tab',
  most = 30,
): Promise<void> {
  for (let press = 0; press < most; press += 1) {
    if (await target.evaluate((element) => element.contains(document.activeElement))) return;
    await page.keyboard.press(key);
  }
  throw new Error(`focus did not reach the target with ${String(most)} presses of ${key}`);
}

test('keyboard only: the skip link, the list, writing and sending', async ({ pair, person }) => {
  const [ada, can] = await pair(PEOPLE.keyboard);
  const dora = await person(PEOPLE.keyboardSecond);
  const t = textsOf(ada);

  // Two conversations for Ada (written with the mouse): Dora's first, then Can's, which is on top.
  const list = ada.page.getByRole('list', { name: t.sidebar('listLabel') });
  await startDirectChat(dora.page, t, ada.displayName);
  await send(dora.page, t, 'ikinci satırdan merhaba');
  await expect(list.getByRole('link', { name: dora.displayName })).toBeVisible();
  await startDirectChat(can.page, t, ada.displayName);
  await send(can.page, t, 'klavyeyle yanıtlar mısın?');

  // Ada, keyboard only from here on.
  const { page } = ada;
  await expect(list.getByRole('link', { name: can.displayName })).toBeVisible();
  await page.keyboard.press('Tab');
  await expect(page.getByRole('link', { name: t.shell('skipToContent') })).toBeFocused();

  // The list: its row takes the focus, the arrow keys move, Enter opens.
  await moveFocusTo(page, list);
  await page.keyboard.press('End');
  await page.keyboard.press('Home');
  await expect(list.getByRole('link', { name: can.displayName })).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await expect(list.getByRole('link', { name: dora.displayName })).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(messageRows(page, t, 'ikinci satırdan merhaba')).toBeVisible();

  await moveFocusTo(page, list, 'Shift+Tab');
  await page.keyboard.press('Home');
  await expect(list.getByRole('link', { name: can.displayName })).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(messageRows(page, t, 'klavyeyle yanıtlar mısın?')).toBeVisible();

  await moveFocusTo(page, composer(page, t));
  await page.keyboard.type('Evet, yalnız klavyeyle.');
  await page.keyboard.press('Enter');
  await expect(messageRows(page, t, 'Evet, yalnız klavyeyle.')).toContainText(t.timeline('sent'));
  await expect(messageRows(can.page, t, 'Evet, yalnız klavyeyle.')).toHaveCount(1);
  await expect(messageRows(dora.page, t, 'Evet, yalnız klavyeyle.')).toHaveCount(0);
});

test('keyboard only: "go to a chat" (Ctrl+K, Ctrl+G from the field), type, Enter', async ({
  pair,
}) => {
  const [ada, can] = await pair(PEOPLE.jump);
  const t = textsOf(ada);
  await startDirectChat(can.page, t, ada.displayName);
  await send(can.page, t, 'buraya atla');

  const { page } = ada;
  await expect(
    page
      .getByRole('list', { name: t.sidebar('listLabel') })
      .getByRole('link', { name: can.displayName }),
  ).toBeVisible();
  // Each row says its place in the whole list (the list draws only the rows in view).
  const firstRow = page
    .getByRole('list', { name: t.sidebar('listLabel') })
    .getByRole('listitem')
    .first();
  await expect(firstRow).toHaveAttribute('aria-posinset', '1');
  await expect(firstRow).toHaveAttribute('aria-setsize', /^[1-9]\d*$/);
  await page.keyboard.press('Control+K');
  const jump = page.getByRole('dialog', { name: t.sidebar('jumpTitle') });
  await expect(jump.getByRole('combobox', { name: t.sidebar('jumpField') })).toBeFocused();
  await page.keyboard.type(can.displayName);
  await expect(jump.getByRole('option', { name: can.displayName, selected: true })).toBeVisible();
  await page.keyboard.press('Enter');
  await expect(jump).toBeHidden();
  await expect(messageRows(page, t, 'buraya atla')).toBeVisible();

  // From the message field Ctrl+K is the field's; Ctrl+G opens the dialog there too (P20 (ha) 3).
  await composer(page, t).focus();
  await page.keyboard.press('Control+G');
  await expect(jump.getByRole('combobox', { name: t.sidebar('jumpField') })).toBeFocused();
  // It opens empty after the jump by Enter above (P20 (hc) 3).
  await expect(jump.getByRole('combobox', { name: t.sidebar('jumpField') })).toHaveValue('');
  await page.keyboard.press('Escape');
  await expect(jump).toBeHidden();
});
