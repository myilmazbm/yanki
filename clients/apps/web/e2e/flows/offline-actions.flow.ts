// Flow B14 (flows.md, P20 (fy), (gk)): what a person can do while the network is cut. The parts
// behind an open conversation's actions are fetched on idle, so after that moment a reaction, an
// edit and a delete made offline queue (with the texts the product has for that) instead of
// replacing the app with an error, and they arrive when the network is back; a message written
// offline and given up never leaves (P20 (gy) 3). A thread opened in
// a fresh page keeps its focus while its list loads, so Escape closes it. A fresh page cut off
// before its idle moment shows a note where the part would have appeared, keeps the rest, and
// loads the part when the connection is back, without a reload.
import { randomUUID } from 'node:crypto';
import type { Page } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import {
  composer,
  messageRows,
  openConversation,
  openFromList,
  rowActions,
  rowMenu,
  send,
  serverHistory,
  startDirectChat,
  textsOf,
  timeline,
} from './chat.ts';
import { PEOPLE_O } from './people.ts';
import type { Texts } from './text.ts';

const ROOT = 'Sevkiyat listesi hazır';
const EDIT_ME = 'Saat 14 gibi çıkarız';
const EDITED = 'Saat 15 gibi çıkarız';
const DELETE_ME = 'Bunu yanlış yere yazdım';
const GIVE_UP = 'Bunu göndermekten vazgeçtim';
const EMOJI = '👍';

/** The chunks of the parts an open conversation's actions need (the build's file names). */
const ACTION_PARTS = [
  'MessageActions-',
  'DeleteDialog-',
  'FailureNote-',
  'ReactButton-',
  'EmojiPicker-',
  'ReactionDetailDialog-',
  'EditorPlace-',
  'MessageEditor-',
  'MentionPicker-',
  'ThreadPanel-',
  'MessageList-',
];

/** The parts of `names` this page has not fetched yet. */
function notFetched(page: Page, names: readonly string[]): Promise<string[]> {
  return page.evaluate(
    (list) =>
      list.filter(
        (name) =>
          !performance
            .getEntriesByType('resource')
            .some((entry) => entry.name.includes(`/assets/${name}`)),
      ),
    names,
  );
}

function pane(page: Page, t: Texts) {
  return page.getByRole('complementary', { name: t.shell('threadPane') });
}

/** Neither the "new version" text nor a part's note is on screen. */
async function noLoadFailure(page: Page, t: Texts): Promise<void> {
  await expect(page.getByText(t.shell('chunkFailed'))).toHaveCount(0);
  await expect(page.getByText(t.shell('partFailed'))).toHaveCount(0);
}

test('offline after the idle preload: a reaction, an edit and a delete queue and arrive', async ({
  pair,
}) => {
  const [ada, can] = await pair(PEOPLE_O.offlineActions, { cuttable: true });
  const t = textsOf(ada);
  const conversationId = await startDirectChat(can.page, t, ada.displayName);
  await send(can.page, t, ROOT);
  await openFromList(ada.page, t, can.displayName);
  await send(ada.page, t, EDIT_ME);
  await send(ada.page, t, DELETE_ME);
  await expect(messageRows(ada.page, t, DELETE_ME)).toContainText(t.timeline('sent'));

  // A thread with a reply (its summary is the way back into it).
  const actions = await rowActions(ada.page, t, ROOT);
  await actions.getByRole('button', { name: t.actions('replyInThread') }).click();
  const reply = pane(ada.page, t).getByRole('textbox', { name: t.composer('replyLabel') });
  await reply.fill('Teşekkürler');
  await reply.press('Enter');
  await expect(
    messageRows(can.page, t, ROOT).getByRole('button', {
      name: t.threads('replies', { count: 1 }),
    }),
  ).toBeVisible();
  await pane(ada.page, t)
    .getByRole('button', { name: t.threadPanel('close') })
    .click();
  await expect(pane(ada.page, t)).toBeHidden();

  // A fresh page: the thread opened from its summary keeps the focus on its heading while its
  // parts load (P20 (gk)), so the first Escape closes it.
  await ada.page.reload();
  await expect(composer(ada.page, t)).toBeEnabled();
  await messageRows(ada.page, t, ROOT)
    .getByRole('button', { name: t.threads('replies', { count: 1 }) })
    .click();
  await expect(
    pane(ada.page, t).getByRole('heading', { name: t.threadPanel('panelTitle') }),
  ).toBeFocused();
  await ada.page.keyboard.press('Escape');
  await expect(pane(ada.page, t)).toBeHidden();
  await expect(ada.page).not.toHaveURL(/[?&]thread=/);

  // The conversation is drawn and the connection open: the parts arrive on idle (the actions
  // were not used in this page before the cut, apart from the thread).
  await expect.poll(() => notFetched(ada.page, ACTION_PARTS), { timeout: 20_000 }).toEqual([]);

  await ada.cut();
  await expect(ada.page.getByText(t.shell('offline'))).toBeVisible();

  // A reaction: the chip shows at once (the pending layer).
  const rootActions = await rowActions(ada.page, t, ROOT);
  await rootActions.getByRole('button', { name: t.reactionPicker('addReaction') }).click();
  await ada.page
    .getByRole('listbox', { name: t.reactionPicker('pickerLabel') })
    .getByRole('option', { name: EMOJI, exact: true })
    .click();
  await expect(
    messageRows(ada.page, t, ROOT).getByRole('button', {
      name: t.reactions('chipLabel', { emoji: EMOJI, count: 1 }),
    }),
  ).toHaveAttribute('aria-pressed', 'true');
  // It says that it waits for the connection, as the other queued writes do (P20 (gy) 5).
  await expect(
    messageRows(ada.page, t, ROOT).getByRole('button', {
      name: t.reactions('chipPendingOffline'),
    }),
  ).toHaveCount(1);

  // An edit: the new text with "will be saved when the connection is back".
  await rowMenu(ada.page, t, EDIT_ME, t.actions('edit'));
  const editor = ada.page.getByRole('textbox', { name: t.composerParts('editLabel') });
  await editor.fill(EDITED);
  await editor.press('Enter');
  await expect(messageRows(ada.page, t, EDITED)).toContainText(t.timeline('savingOffline'));

  // A delete: the stub with "will be deleted when the connection is back" (P20 (gm)).
  await rowMenu(ada.page, t, DELETE_ME, t.actions('delete'));
  await ada.page
    .getByRole('dialog', { name: t.actions('deleteTitle') })
    .getByRole('button', { name: t.actions('confirmDelete') })
    .click();
  await expect(messageRows(ada.page, t, t.timeline('deletingOffline'))).toHaveCount(1);

  // A message written offline, then given up before it left: the row goes (P20 (gy) 3).
  await send(ada.page, t, GIVE_UP);
  const queued = messageRows(ada.page, t, GIVE_UP);
  await expect(queued).toContainText(t.timeline('pendingOffline'));
  await queued.getByRole('button', { name: t.timeline('giveUp'), exact: true }).click();
  await expect(messageRows(ada.page, t, GIVE_UP)).toHaveCount(0);
  await noLoadFailure(ada.page, t);

  // The network is back: all three arrive (Can's screen and the server).
  await ada.restore();
  await expect(
    messageRows(can.page, t, ROOT).getByRole('button', {
      name: t.reactions('chipLabel', { emoji: EMOJI, count: 1 }),
    }),
  ).toHaveAttribute('aria-pressed', 'false');
  await expect(messageRows(can.page, t, EDITED)).toContainText(t.timeline('edited'));
  await expect(messageRows(can.page, t, DELETE_ME)).toHaveCount(0);
  await expect(messageRows(ada.page, t, t.timeline('deletingOffline'))).toHaveCount(0);
  const history = await serverHistory(can.api, conversationId);
  expect(history.find((message) => message.body === EDITED)?.editedAt).toBeDefined();
  expect(history.filter((message) => message.deletedAt !== undefined)).toHaveLength(1);
  // The given-up message was never sent: not on Can's screen, not on the server.
  expect(history.some((message) => message.body === GIVE_UP)).toBe(false);
  await expect(messageRows(can.page, t, GIVE_UP)).toHaveCount(0);
  await expect(messageRows(ada.page, t, GIVE_UP)).toHaveCount(0);
  await noLoadFailure(ada.page, t);
});

test('a fresh page cut off before its idle moment: a note in place, the part when back', async ({
  person,
}) => {
  const eda = await person(PEOPLE_O.freshPage, { cuttable: true });
  const t = textsOf(eda);
  // A channel of her own with one message (made through the API, written in the app).
  const team = await eda.api.post<{ team: { id: string } }>('/api/v1/teams', {
    requestId: randomUUID(),
    name: 'Kesinti',
  });
  const channel = await eda.api.post<{ conversation: { id: string } }>(
    `/api/v1/teams/${team.team.id}/channels`,
    { requestId: randomUUID(), title: 'hazırlık', visibility: 'private' },
  );
  await openConversation(eda.page, t, channel.conversation.id);
  await send(eda.page, t, ROOT);
  await expect(messageRows(eda.page, t, ROOT)).toContainText(t.timeline('sent'));

  // The row's actions cannot be fetched in the next page (the network goes before they are).
  const part = /\/assets\/MessageActions-[^/]*\.js/;
  await eda.context.route(part, (route) => route.abort('internetdisconnected'));
  await eda.page.reload();
  await expect(composer(eda.page, t)).toBeEnabled();
  await eda.cut();

  // Pointing at the message: the note where its actions would be; the rest stays.
  const row = messageRows(eda.page, t, ROOT);
  await row.hover();
  await expect(row.getByText(t.shell('partFailed'))).toBeVisible();
  await expect(eda.page.getByText(t.shell('chunkFailed'))).toHaveCount(0);
  await expect(timeline(eda.page, t)).toBeVisible();
  await expect(composer(eda.page, t)).toBeVisible();

  // The network is back: the actions load by themselves, in the same page.
  await eda.context.unroute(part);
  await eda.restore();
  await expect(row.getByRole('group', { name: t.actions('actionsLabel') })).toBeVisible();
  await expect(row.getByText(t.shell('partFailed'))).toHaveCount(0);
});
