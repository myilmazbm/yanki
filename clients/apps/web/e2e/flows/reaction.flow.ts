// Flow B4 (flows.md): a reaction added from the picker shows on both screens and counts live;
// pressing a chip adds or takes back one's own; the menu, opened with the mouse, shows who
// reacted; the server's reaction detail agrees.
import type { Page } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import {
  messageRows,
  openFromList,
  rowActions,
  rowMenu,
  send,
  serverHistory,
  startDirectChat,
  textsOf,
} from './chat.ts';
import { PEOPLE_M } from './people.ts';
import type { Texts } from './text.ts';

const BODY = 'Yarın 10:00 uygun mu?';
const EMOJI = '👍';

/** The reaction chip of the row, by its accessible name's start ("👍 2 reactions"). */
function chip(page: Page, t: Texts, count: number) {
  return messageRows(page, t, BODY)
    .getByRole('group', { name: t.reactions('summaryLabel') })
    .getByRole('button', { name: t.reactions('chipLabel', { emoji: EMOJI, count }) });
}

test('reaction: add from the picker, count live, take back, who reacted', async ({ pair }) => {
  const [ada, can] = await pair(PEOPLE_M.reaction);
  const t = textsOf(ada);
  const conversationId = await startDirectChat(can.page, t, ada.displayName);
  await send(can.page, t, BODY);
  await openFromList(ada.page, t, can.displayName);

  // Ada reacts from the row's picker (the mouse).
  const actions = await rowActions(ada.page, t, BODY);
  await actions.getByRole('button', { name: t.reactionPicker('addReaction') }).click();
  await ada.page
    .getByRole('listbox', { name: t.reactionPicker('pickerLabel') })
    .getByRole('option', { name: EMOJI, exact: true })
    .click();
  await expect(chip(ada.page, t, 1)).toHaveAttribute('aria-pressed', 'true');
  await expect(chip(can.page, t, 1)).toHaveAttribute('aria-pressed', 'false');

  // Can adds his by pressing the chip: two on both screens.
  await chip(can.page, t, 1).click();
  await expect(chip(can.page, t, 2)).toHaveAttribute('aria-pressed', 'true');
  await expect(chip(ada.page, t, 2)).toBeVisible();

  // Ada takes hers back: one, Can's.
  await chip(ada.page, t, 2).click();
  await expect(chip(ada.page, t, 1)).toHaveAttribute('aria-pressed', 'false');
  await expect(chip(can.page, t, 1)).toHaveAttribute('aria-pressed', 'true');

  // Who reacted, from the menu opened with the mouse.
  await rowMenu(ada.page, t, BODY, t.actions('showReactions'));
  const detail = ada.page.getByRole('dialog', { name: t.reactionPicker('detailTitle') });
  await expect(
    detail.getByRole('list', { name: t.reactionPicker('detailListLabel', { emoji: EMOJI }) }),
  ).toContainText(can.displayName);
  await expect(detail).not.toContainText(ada.displayName);

  // The server's detail: Can only.
  const messageId = (await serverHistory(ada.api, conversationId)).find(
    (message) => message.body === BODY,
  )?.id;
  await expect
    .poll(async () => {
      const users = await ada.api.get<{ userIds: string[] }>(
        `/api/v1/conversations/${conversationId}/messages/${messageId ?? ''}/reactions?emoji=${encodeURIComponent(EMOJI)}`,
      );
      return users.userIds;
    })
    .toEqual([can.userId]);
});
