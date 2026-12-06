// Flow B19 (flows.md, docs/m3-plan.md P20 (hc) (1)): a mention inside a thread reply the reader
// never drew does not silently become read. The reader opens the channel and reads it to its end:
// the cursor passes the reply (the server's mention count goes to 0, as the protocol says), but
// the Activity item stays unread and the root's reply button says that the replies mention them.
// Opening the thread draws the reply: both clear.
import type { Page } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import { chatList, messageRows, openConversation, rowActions, send, textsOf } from './chat.ts';
import { PEOPLE_U } from './people.ts';
import { channelByApi } from './teams.ts';
import type { Texts } from './text.ts';

const ROOT = 'Sevkiyat 4712 için plan lazım';
const REPLY = 'yükleme saatini sen yazar mısın?';

function pane(page: Page, t: Texts) {
  return page.getByRole('complementary', { name: t.shell('threadPane') });
}

test('seen: a mention in a reply never drawn stays unread in Activity until drawn', async ({
  pair,
}) => {
  const [ada, can] = await pair(PEOPLE_U.seen);
  const t = textsOf(ada);
  const channelId = await channelByApi(ada, [can], 'Sevkiyat Ekibi', 'plan');
  await openConversation(ada.page, t, channelId);
  await send(ada.page, t, ROOT);

  // Ada answers in the thread and mentions Can there: the channel's newest message is the reply.
  const actions = await rowActions(ada.page, t, ROOT);
  await actions.getByRole('button', { name: t.actions('replyInThread') }).click();
  const field = pane(ada.page, t).getByRole('textbox', { name: t.composer('replyLabel') });
  await field.pressSequentially('@');
  await field.pressSequentially(can.displayName);
  await ada.page
    .getByRole('listbox', { name: t.composerParts('mentionListLabel') })
    .getByRole('option', { name: can.displayName })
    .click();
  await field.pressSequentially(REPLY);
  await field.press('Enter');
  await expect(
    pane(ada.page, t).getByRole('article', { description: REPLY }).getByText(t.timeline('sent')),
  ).toBeVisible();

  // Can's Activity has the item, unread.
  const activity = async (): Promise<void> => {
    await can.page.getByRole('link', { name: t.shell('navActivity'), exact: true }).click();
  };
  const item = can.page
    .getByRole('list', { name: t.activity('listLabel') })
    .getByRole('link')
    .filter({ hasText: REPLY });
  await activity();
  await expect(item).toContainText(t.activity('unread'));

  // Can opens the channel (not the thread) and reads it to its end: the cursor passes the reply.
  const openChannel = async (): Promise<void> => {
    await can.page.getByRole('link', { name: t.shell('navChat'), exact: true }).click();
    await chatList(can.page, t).getByRole('link', { name: 'plan' }).click();
    await expect(messageRows(can.page, t, ROOT)).toBeVisible();
  };
  await openChannel();
  await expect
    .poll(async () => {
      const sync = await can.api.get<{
        conversations: {
          id: string;
          lastSeq: string;
          lastReadSeq: string;
          mentionCount?: number;
        }[];
      }>('/api/v1/sync');
      const row = sync.conversations.find((entry) => entry.id === channelId);
      return row === undefined
        ? 'none'
        : `${row.lastReadSeq}/${row.lastSeq} ${String(row.mentionCount ?? 0)}`;
    })
    .toMatch(/^(\d+)\/\1 0$/);

  // The root's reply button says that the replies mention Can; Activity still says unread.
  const button = messageRows(can.page, t, ROOT).getByRole('button', {
    name: t.threads('replies', { count: 1 }),
  });
  await expect(button).toContainText(t.threads('unseenMention'));
  await activity();
  await expect(item).toContainText(t.activity('unread'));

  // The root's button opens the thread: the reply is drawn, and both signals clear.
  await openChannel();
  await button.click();
  await expect(pane(can.page, t).getByRole('article', { description: REPLY })).toBeVisible();
  await expect(button).not.toContainText(t.threads('unseenMention'));
  await activity();
  await expect(item).toHaveCount(1);
  await expect(item).not.toContainText(t.activity('unread'));
});
