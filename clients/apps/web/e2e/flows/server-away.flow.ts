// Flow A19 (flows.md): the page opens while the node does not answer. Its document and first scripts
// arrive (the node went away right after), everything else is refused: the session lookup, the
// engine's part, the socket. The start screen says it tries again by itself; when the node answers
// again the page gets in without a click.
import { expect, test } from './fixtures.ts';
import { textsOf } from './chat.ts';
import { PEOPLE_START } from './people.ts';

test('the server is away when the page opens: it gets in by itself when the server is back', async ({
  person,
}) => {
  const ada = await person(PEOPLE_START.serverAway);
  const t = textsOf(ada);
  const { page, context } = ada;
  const list = page.getByRole('heading', { name: t.sidebar('listTitle') });
  await expect(list).toBeVisible();

  const asked: string[] = [];
  const refused = (url: URL) =>
    url.pathname.startsWith('/api/') || url.pathname.startsWith('/assets/engine-');
  await context.route(refused, async (route) => {
    asked.push(new URL(route.request().url()).pathname);
    await route.abort('connectionrefused');
  });
  // Counted here, not with `openSockets`: that still holds the socket of the page before the reload
  // (the browser reports no close for a page that is gone).
  let sockets = 0;
  page.on('websocket', () => (sockets += 1));
  await page.reload();
  await expect(
    page.getByText(`${t.shell('serverUnreachable')} ${t.shell('retryingItself')}`),
  ).toBeVisible();
  await expect(page.getByRole('button', { name: t.shell('retry'), exact: true })).toBeVisible();
  // It does try: the first lookup and two more, by itself.
  const lookups = () => asked.filter((path) => path === '/api/v1/auth/session').length;
  await expect.poll(lookups).toBeGreaterThanOrEqual(3);
  expect(asked.some((path) => path.startsWith('/assets/engine-'))).toBe(true);
  await expect(list).toBeHidden();
  expect(sockets).toBe(0);

  // The node is back. Nothing is clicked; the longest wait at this point is 24 s.
  await context.unroute(refused);
  await expect(list).toBeVisible({ timeout: 40_000 });
  await expect.poll(() => sockets).toBe(1);
});
