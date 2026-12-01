// Flow 6 (flows.md): signing out with a send still pending asks first; signing out deletes this
// browser's chat data and ends the session on the server.
import { expect, test } from './fixtures.ts';
import {
  localChatDatabases,
  messageRows,
  send,
  signOut,
  startDirectChat,
  textsOf,
} from './chat.ts';
import { PEOPLE } from './people.ts';

test('sign-out asks about pending sends, then deletes local data', async ({ pair }) => {
  const [ada, can] = await pair(PEOPLE.signOut, { cuttable: true });
  const t = textsOf(ada);
  const { page } = ada;
  await startDirectChat(page, t, can.displayName);

  await expect.poll(() => localChatDatabases(page)).toEqual([`yanki-chat-${ada.userId}`]);

  // A send still waiting for the connection: signing out asks first, and "cancel" stays.
  await ada.cut();
  await send(page, t, 'gönderilmeyi bekleyen');
  await signOut(page, t, ada.displayName);
  const warning = page.getByRole('dialog', { name: t.data('pendingTitle') });
  await expect(warning).toBeVisible();
  await warning.getByRole('button', { name: t.data('pendingStay') }).click();
  await expect(warning).toBeHidden();
  await expect(messageRows(page, t, 'gönderilmeyi bekleyen')).toBeVisible();

  // Once it has gone out, sign-out asks nothing: local data is deleted, the session ends.
  await ada.restore();
  await expect(messageRows(page, t, 'gönderilmeyi bekleyen')).toContainText(t.timeline('sent'));
  await signOut(page, t, ada.displayName);
  await expect(page).toHaveURL(/\/signin/);
  await expect(page.getByText(t.auth('signOutDone'))).toBeVisible();
  expect(await localChatDatabases(page)).toEqual([]);
  expect(await ada.api.status('GET', '/api/v1/auth/session')).toBe(401);
});
