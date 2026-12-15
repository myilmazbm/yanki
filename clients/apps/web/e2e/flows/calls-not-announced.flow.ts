// Flow B22 (flows.md): the build's feature level is 5 on both sides (m5-level5), and the flows'
// node has no media node and no push, so calls and push are not announced to it (docs/protocol.md
// "Düzey 5 (T16)"): its Welcome says level 5 without `callsEnabled` and without a push key, and the
// page asks for nothing of calls once it has been idle: no calls chunk, no call, meeting, device
// or push request.
import { expect, test } from './fixtures.ts';
import { PEOPLE_CALLS } from './people.ts';
import { texts } from './text.ts';

interface WelcomeJson {
  readonly featureLevel?: number;
  readonly limits?: { readonly callsEnabled?: boolean; readonly webPushPublicKey?: string };
}

/** What a page that loads or uses calls would ask for (the calls chunk, the M5 routes). */
const CALLS_REQUEST =
  /^\/assets\/calls(\.lazy)?-|^\/api\/v1\/(calls|meetings|devices|push)(\/|$)|^\/api\/v1\/conversations\/[^/]+\/calls$/;

test('level 5 without a media node: the Welcome announces no calls and the page asks for nothing of them', async ({
  person,
}) => {
  const t = texts('tr');
  const ada = await person(PEOPLE_CALLS.notAnnounced);
  const { page } = ada;

  const asked: string[] = [];
  page.on('request', (request) => {
    const path = new URL(request.url()).pathname;
    if (CALLS_REQUEST.test(path)) asked.push(`${request.method()} ${path}`);
  });
  const welcomes: WelcomeJson[] = [];
  page.on('websocket', (socket) => {
    socket.on('framereceived', ({ payload }) => {
      if (typeof payload !== 'string') return;
      const frame = JSON.parse(payload) as { welcome?: WelcomeJson };
      if (frame.welcome !== undefined) welcomes.push(frame.welcome);
    });
  });

  // From a fresh load, with everything above listening.
  await page.reload();
  await expect(page.getByRole('heading', { name: t.sidebar('listTitle') })).toBeVisible();
  await expect.poll(() => welcomes.length).toBeGreaterThan(0);
  expect(welcomes[0]?.featureLevel).toBe(5);
  expect(welcomes[0]?.limits?.callsEnabled ?? false).toBe(false);
  expect(welcomes[0]?.limits?.webPushPublicKey ?? '').toBe('');

  // The calls' loader would import its chunk at the first idle period after the Welcome: let the
  // page pass two of them, and see the small chunk it loads at idle at every level arrive.
  const idleTwice = (): Promise<void> =>
    page.evaluate(async () => {
      for (let i = 0; i < 2; i += 1)
        await new Promise<void>((resolve) => {
          requestIdleCallback(() => {
            resolve();
          });
        });
    });
  await idleTwice();
  await expect
    .poll(() =>
      page.evaluate(() =>
        performance
          .getEntriesByType('resource')
          .some((entry) => /\/assets\/unavailable-[\w-]+\.js$/.test(new URL(entry.name).pathname)),
      ),
    )
    .toBe(true);
  await idleTwice();

  expect(asked, 'nothing of calls was asked for').toEqual([]);
});
