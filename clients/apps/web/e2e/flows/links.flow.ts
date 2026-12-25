// Flow B18 (flows.md): a link to one of the app's own messages, copied from the message's menu and
// pasted into another conversation, is followed in the same tab and lands on that message (P20
// (gi)); a link out of the app still opens apart.
import { randomUUID } from 'node:crypto';
import { expect, test } from './fixtures.ts';
import type { Person } from './fixtures.ts';
import {
  composer,
  messageRows,
  openConversation,
  rowActions,
  rowMenu,
  send,
  serverHistory,
  textsOf,
} from './chat.ts';
import { PEOPLE_K } from './people.ts';

/** A team of `owner` alone with two channels, made through the API; the channels' ids. */
async function twoChannels(owner: Person, titles: readonly [string, string]): Promise<string[]> {
  const created = await owner.api.post<{ team: { id: string } }>('/api/v1/teams', {
    requestId: randomUUID(),
    name: 'Bağlantılar',
  });
  const ids: string[] = [];
  for (const title of titles) {
    const made = await owner.api.post<{ conversation: { id: string } }>(
      `/api/v1/teams/${created.team.id}/channels`,
      { requestId: randomUUID(), title, visibility: 'private' },
    );
    ids.push(made.conversation.id);
  }
  return ids;
}

test('a copied message link pasted into another conversation opens that message in the same tab', async ({
  person,
  rig,
}) => {
  const ada = await person(PEOPLE_K.links);
  const t = textsOf(ada);
  const [plans = '', notes = ''] = await twoChannels(ada, ['planlar', 'notlar']);

  // The message to link to; its link is copied from its menu.
  await openConversation(ada.page, t, plans);
  await send(ada.page, t, 'Sevkiyat planı burada');
  await expect.poll(async () => (await serverHistory(ada.api, plans)).length).toBe(1);
  const target = (await serverHistory(ada.api, plans)).at(0);
  if (target === undefined) throw new Error('message not stored');
  await ada.context.grantPermissions(['clipboard-read', 'clipboard-write'], {
    origin: rig.baseUrl,
  });
  await rowMenu(ada.page, t, 'Sevkiyat planı burada', t.actions('copyLink'));
  const link = `${rig.baseUrl}/chat/${plans}?seq=${target.seq}&message=${target.id}`;
  await expect.poll(() => ada.page.evaluate(() => navigator.clipboard.readText())).toBe(link);
  // Enough after it that the conversation opened at its newest messages would not show it.
  for (let index = 1; index <= 40; index += 1) await send(ada.page, t, `ara ${String(index)}`);
  await expect
    .poll(async () => (await serverHistory(ada.api, plans)).length, { timeout: 30_000 })
    .toBe(41);

  // Pasted into the other channel with an address of another site beside it.
  await openConversation(ada.page, t, notes);
  const field = composer(ada.page, t);
  await field.fill('Plan: ');
  await field.press('End');
  await field.press('Control+V');
  await field.pressSequentially(' ve https://corp.example/rehber');
  await field.press('Enter');
  const row = messageRows(ada.page, t, 'Plan: ');
  const own = row.getByRole('link', { name: link });
  const away = row.getByRole('link', { name: 'https://corp.example/rehber' });
  await expect(own).toBeVisible();
  // Drawn as the plain address; only the link out of the app opens apart.
  await expect(own).not.toHaveAttribute('target');
  await expect(away).toHaveAttribute('target', '_blank');
  await expect(away).toHaveAttribute('rel', 'noopener noreferrer');

  await own.click();
  // The same tab: no other page opened, the conversation of the link shows its message, marked
  // and focused.
  await expect(ada.page).toHaveURL(new RegExp(`/chat/${plans}`));
  expect(ada.context.pages()).toHaveLength(1);
  const shown = messageRows(ada.page, t, 'Sevkiyat planı burada');
  await expect(shown).toBeInViewport();
  await expect(shown).toHaveAttribute('aria-current', 'true');
  await expect(shown).toBeFocused();

  // A reply's link, copied in the thread pane, opens its thread with the reply marked and focused
  // (m5-fix-web-threads), on a page that never had the thread open.
  const actions = await rowActions(ada.page, t, 'Sevkiyat planı burada');
  await actions.getByRole('button', { name: t.actions('replyInThread') }).click();
  const pane = ada.page.getByRole('complementary', { name: t.shell('threadPane') });
  const replyField = pane.getByRole('textbox', { name: t.composer('replyLabel') });
  for (let index = 1; index <= 25; index += 1) {
    await replyField.fill(index === 2 ? 'Palet sayısı on iki' : `yanıt ${String(index)}`);
    await replyField.press('Enter');
  }
  const reply = pane.getByRole('article', { description: 'Palet sayısı on iki' });
  await expect(reply.getByText(t.timeline('sent'), { exact: true })).toBeAttached();
  await reply.hover();
  await reply.getByRole('button', { name: t.actions('moreActions') }).click();
  await ada.page.getByRole('menuitem', { name: t.actions('copyLink') }).click();
  await expect
    .poll(() => ada.page.evaluate(() => navigator.clipboard.readText()))
    .toContain(`thread=${target.id}`);
  await openConversation(ada.page, t, notes);
  await field.fill('Yanıt: ');
  await field.press('End');
  await field.press('Control+V');
  await field.press('Enter');
  await messageRows(ada.page, t, 'Yanıt: ').getByRole('link').click();
  await expect(reply).toHaveAttribute('aria-current', 'true');
  await expect(reply).toBeInViewport();
  await expect(reply).toBeFocused();

  // Followed again with the panel scrolled elsewhere (here: at the reply that holds the link): the
  // same address while the jump lasts, and once it ended and the address lost its `seq`.
  await replyField.press('Control+V');
  await replyField.press('Enter');
  const again = pane.getByRole('link', { name: `thread=${target.id}` });
  await expect(again).toBeInViewport();
  await expect(reply).not.toBeInViewport();
  await expect(ada.page).toHaveURL(/[?&]seq=/);
  await again.click();
  await expect(reply).toBeInViewport();
  await expect(reply).toBeFocused();
  await ada.page
    .getByRole('button', { name: t.timeline('newMessagesButton', { count: 0 }) })
    .click();
  await expect(ada.page).not.toHaveURL(/[?&]seq=/);
  // The list is drawn anew when the jump ends: a link found a moment earlier may be gone, so the scroll is tried again.
  await expect(async () => again.scrollIntoViewIfNeeded()).toPass();
  await expect(reply).not.toBeInViewport();
  await again.click();
  await expect(reply).toBeInViewport();
  await expect(reply).toBeFocused();
});
