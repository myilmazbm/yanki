// Flows 11 and 12 (flows.md): one person uses the keyboard only: the skip link, the list's arrow
// keys, the writing field and sending; and "go to a chat" (Ctrl+K). The other person uses the mouse.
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

test('keyboard only: the skip link, the list, writing and sending', async ({ pair }) => {
  const [ada, can] = await pair(PEOPLE.keyboard);
  const t = textsOf(ada);

  // Can writes first (with the mouse).
  await startDirectChat(can.page, t, ada.displayName);
  await send(can.page, t, 'klavyeyle yanıtlar mısın?');

  // Ada, keyboard only from here on.
  const { page } = ada;
  const list = page.getByRole('list', { name: t.sidebar('listLabel') });
  await expect(list.getByRole('link', { name: can.displayName })).toBeVisible();
  await page.keyboard.press('Tab');
  await expect(page.getByRole('link', { name: t.shell('skipToContent') })).toBeFocused();

  // The list: its row takes the focus, the arrow keys move, Enter opens.
  await moveFocusTo(page, list);
  await page.keyboard.press('End');
  await page.keyboard.press('Home');
  await expect(list.getByRole('link', { name: can.displayName })).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(messageRows(page, t, 'klavyeyle yanıtlar mısın?')).toBeVisible();

  await moveFocusTo(page, composer(page, t));
  await page.keyboard.type('Evet, yalnız klavyeyle.');
  await page.keyboard.press('Enter');
  await expect(messageRows(page, t, 'Evet, yalnız klavyeyle.')).toContainText(t.timeline('sent'));
  await expect(messageRows(can.page, t, 'Evet, yalnız klavyeyle.')).toHaveCount(1);
});

test('keyboard only: "go to a chat" (Ctrl+K), type, Enter', async ({ pair }) => {
  // Known defect (reported by m3-quality, step A): the dialog puts the focus on its close button,
  // not on the name field, so what the person types goes nowhere and Enter closes the dialog.
  // Remove this line with the fix; the flow then must pass.
  test.fail(true, 'Ctrl+K focuses the dialog close button, not the name field');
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
  await page.keyboard.press('Control+K');
  const jump = page.getByRole('dialog', { name: t.sidebar('jumpTitle') });
  await expect(jump.getByRole('combobox', { name: t.sidebar('jumpField') })).toBeFocused();
  await page.keyboard.type(can.displayName);
  await expect(jump.getByRole('option', { name: can.displayName, selected: true })).toBeVisible();
  await page.keyboard.press('Enter');
  await expect(jump).toBeHidden();
  await expect(messageRows(page, t, 'buraya atla')).toBeVisible();
});
