// Flow B3 (flows.md): a reply in a thread goes to the side pane, not the main timeline (T1); the
// root's summary counts the replies live on both sides; the pane closes with Escape.
import type { Locator, Page } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import {
  composer,
  messageRows,
  openFromList,
  rowActions,
  send,
  serverHistory,
  shownBodies,
  startDirectChat,
  textsOf,
} from './chat.ts';
import { bytes, dropFiles } from './files.ts';
import { PEOPLE_M } from './people.ts';
import type { Texts } from './text.ts';

function pane(page: Page, t: Texts) {
  return page.getByRole('complementary', { name: t.shell('threadPane') });
}

function replies(page: Page, t: Texts) {
  return pane(page, t).getByRole('feed', { name: t.threadPanel('repliesLabel') });
}

test('thread: replies in the side pane, counted on the root, live both ways', async ({ pair }) => {
  const [ada, can] = await pair(PEOPLE_M.thread);
  const t = textsOf(ada);
  const conversationId = await startDirectChat(can.page, t, ada.displayName);
  await send(can.page, t, 'Toplantı notları ekte');
  await openFromList(ada.page, t, can.displayName);

  // Ada opens the thread from the row's actions (the mouse) and replies there.
  const actions = await rowActions(ada.page, t, 'Toplantı notları ekte');
  await actions.getByRole('button', { name: t.actions('replyInThread') }).click();
  await expect(pane(ada.page, t)).toBeVisible();
  await expect(ada.page).toHaveURL(/[?&]thread=/);
  const paneField = pane(ada.page, t).getByRole('textbox', { name: t.composer('replyLabel') });
  await paneField.fill('Ekledim, bakarsın');
  await paneField.press('Enter');
  await expect(replies(ada.page, t).getByRole('article', { description: 'Ekledim' })).toBeVisible();
  await expect.poll(() => shownBodies(ada.page, t)).toEqual(['Toplantı notları ekte']);

  // Can: the root counts one reply; its button opens the pane with the reply; he answers.
  const root = messageRows(can.page, t, 'Toplantı notları ekte');
  await root.getByRole('button', { name: t.threads('replies', { count: 1 }) }).click();
  await expect(replies(can.page, t).getByRole('article', { description: 'Ekledim' })).toBeVisible();
  await pane(can.page, t)
    .getByRole('textbox', { name: t.composer('replyLabel') })
    .fill('Teşekkürler');
  await pane(can.page, t)
    .getByRole('textbox', { name: t.composer('replyLabel') })
    .press('Enter');
  await expect(
    replies(ada.page, t).getByRole('article', { description: 'Teşekkürler' }),
  ).toBeVisible();
  await expect(
    messageRows(ada.page, t, 'Toplantı notları ekte').getByRole('button', {
      name: t.threads('replies', { count: 2 }),
    }),
  ).toBeVisible();
  expect(await shownBodies(can.page, t)).toEqual(['Toplantı notları ekte']);

  // Escape in the pane closes it; the main writing field is still there.
  await replies(ada.page, t).getByRole('article').first().focus();
  await ada.page.keyboard.press('Escape');
  await expect(pane(ada.page, t)).toBeHidden();
  await expect(composer(ada.page, t)).toBeVisible();

  // The server: two replies under the root, none of them in the main line's count.
  const history = await serverHistory(can.api, conversationId);
  const rootId = history.find((message) => message.body === 'Toplantı notları ekte')?.id;
  expect(history.filter((message) => message.parentId === rootId).map((m) => m.body)).toEqual([
    'Ekledim, bakarsın',
    'Teşekkürler',
  ]);
  const page = await can.api.get<{ replies: { body?: string }[] }>(
    `/api/v1/conversations/${conversationId}/threads/${rootId ?? ''}`,
  );
  expect(page.replies.map((reply) => reply.body)).toEqual(['Ekledim, bakarsın', 'Teşekkürler']);

  // A thread taller than the pane opens at its newest reply, and an own reply comes into view also
  // for one who had scrolled up; another person's does not move them (m5-fix-web-threads).
  const canField = pane(can.page, t).getByRole('textbox', { name: t.composer('replyLabel') });
  for (let index = 1; index <= 25; index += 1) {
    await canField.fill(`sıra ${String(index)} son`);
    await canField.press('Enter');
  }
  await expect(replies(can.page, t).getByRole('article').last()).toBeInViewport();
  await messageRows(ada.page, t, 'Toplantı notları ekte')
    .getByRole('button', { name: t.threads('replies', { count: 27 }) })
    .click();
  const reply = (body: string) => replies(ada.page, t).getByRole('article', { description: body });
  await expect(reply('sıra 25 son')).toBeInViewport();
  await canField.fill('altta kalmaz');
  await canField.press('Enter');
  await expect(reply('altta kalmaz')).toBeInViewport();
  await reply('altta kalmaz').hover();
  await ada.page.mouse.wheel(0, -4_000);
  await expect(reply('Ekledim')).toBeInViewport();
  await canField.fill('yukarıdakini oynatmaz');
  await canField.press('Enter');
  await expect(reply('yukarıdakini oynatmaz')).toBeAttached();
  await expect(reply('Ekledim')).toBeInViewport();
  await paneField.fill('gördüm');
  await paneField.press('Enter');
  await expect(reply('gördüm')).toBeInViewport();

  // An edit in progress outlives the pane; files dropped on its field are the thread's, as anywhere
  // else in the pane.
  await reply('gördüm').hover();
  await reply('gördüm')
    .getByRole('button', { name: t.actions('moreActions') })
    .click();
  await ada.page.getByRole('menuitem', { name: t.actions('edit') }).click();
  const editor = pane(ada.page, t).getByRole('textbox', { name: t.composerParts('editLabel') });
  await editor.pressSequentially(', geliyorum');
  await pane(ada.page, t)
    .getByRole('button', { name: t.threadPanel('close') })
    .click();
  await expect(pane(ada.page, t)).toBeHidden();
  await messageRows(ada.page, t, 'Toplantı notları ekte')
    .getByRole('button', { name: t.threads('lastReply', { time: '' }) })
    .click();
  await expect(editor).toHaveValue('gördüm, geliyorum');
  await dropFiles(editor, [bytes('not.txt', 100, 'text/plain')]);
  const trays = (within: Page | Locator) =>
    within.getByRole('region', { name: t.files('trayLabel') });
  await expect(trays(pane(ada.page, t))).toBeVisible();
  await expect(trays(ada.page)).toHaveCount(1);
});
