// Flow 1 (flows.md): a browser without a session sees the sign-in page; a seeded user's browser
// opens the app with the production policy in force, and the session token never reaches script.
import { expect, test } from './fixtures.ts';
import { PEOPLE } from './people.ts';
import { texts } from './text.ts';

test('session: sign-in page without a session, the app with one', async ({
  person,
  stranger,
  pageGuard,
}) => {
  const t = texts('tr');

  const nobody = await stranger();
  await nobody.goto('/chat');
  await expect(nobody).toHaveURL(/\/signin/);
  await expect(nobody.getByRole('heading', { name: t.auth('title') })).toBeVisible();

  const ada = await person(PEOPLE.session);
  const { page } = ada;
  await expect(page).toHaveURL(/\/chat$/);
  await expect(
    page.getByRole('button', { name: t.shell('account', { name: ada.displayName }) }),
  ).toBeVisible();
  await expect(page.getByRole('heading', { name: t.sidebar('listTitle') })).toBeVisible();

  // The cookie is HttpOnly: script sees no session.
  expect(await page.evaluate(() => document.cookie)).not.toContain('yanki_session');

  // The policy is enforced, not only sent: an inline script is refused and reported (the guard
  // records it; this flow takes it back out after checking it arrived).
  const ran = await page.evaluate(() => {
    const script = document.createElement('script');
    script.textContent = 'window.__inlineRan = true;';
    document.head.append(script);
    return (window as unknown as { __inlineRan?: boolean }).__inlineRan === true;
  });
  expect(ran).toBe(false);
  await expect
    .poll(() => pageGuard.violations)
    .toEqual([expect.stringMatching(/^script-src-elem inline/)]);
  pageGuard.violations.length = 0;

  // A reload keeps the session.
  await page.reload();
  await expect(page.getByRole('heading', { name: t.sidebar('listTitle') })).toBeVisible();
});
