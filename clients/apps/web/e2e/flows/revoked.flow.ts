// Flows 7 and 8 (flows.md): a session ended from elsewhere (an administrator revokes it) deletes
// the browser's local chat data at once, whether the app is open (live) or opened afterwards.
import { expect, test } from './fixtures.ts';
import { localChatDatabases, textsOf } from './chat.ts';
import { ADMIN, PEOPLE } from './people.ts';

test('revoked while the app is open: back to sign-in, local data deleted', async ({
  person,
  serverAs,
}) => {
  const ada = await person(PEOPLE.revokedLive);
  const t = textsOf(ada);
  const { page } = ada;
  await expect(page.getByRole('heading', { name: t.sidebar('listTitle') })).toBeVisible();
  await expect.poll(() => localChatDatabases(page)).toEqual([`yanki-chat-${ada.userId}`]);

  const admin = await serverAs(ADMIN);
  expect(await admin.status('DELETE', `/api/v1/admin/sessions/${ada.sessionId}`)).toBe(204);

  await expect(page).toHaveURL(/\/signin/);
  await expect(page.getByText(t.auth('sessionRevoked'))).toBeVisible();
  await expect.poll(() => localChatDatabases(page)).toEqual([]);
});

test('revoked while the app was closed: deleted at the next page load', async ({
  person,
  serverAs,
}) => {
  const ada = await person(PEOPLE.revokedAtLoad);
  const t = textsOf(ada);
  await expect(ada.page.getByRole('heading', { name: t.sidebar('listTitle') })).toBeVisible();
  await expect.poll(() => localChatDatabases(ada.page)).toEqual([`yanki-chat-${ada.userId}`]);
  await ada.page.close();

  const admin = await serverAs(ADMIN);
  expect(await admin.status('DELETE', `/api/v1/admin/sessions/${ada.sessionId}`)).toBe(204);

  const page = await ada.newTab('/chat');
  await expect(page).toHaveURL(/\/signin/);
  await expect(page.getByRole('heading', { name: t.auth('title') })).toBeVisible();
  await expect.poll(() => localChatDatabases(page)).toEqual([]);
});
