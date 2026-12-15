// Flow B23 (flows.md): B22's other half. The test node has a media node's name and address
// (rig/global-setup.ts) and no key for it, so it announces calls and contacts nothing: its
// Welcome says level 5 with `callsEnabled`, and the page, once idle, loads the calls' chunk
// (docs/protocol.md "Düzey 5 (T16)"; the gate is `features/calls/loader.tsx`). The proof that the
// real Welcome reaches the loader's gate, not a test's hand-written one.
import { expect, test } from './fixtures.ts';
import { PEOPLE_CALLS } from './people.ts';
import { texts } from './text.ts';

interface WelcomeJson {
  readonly featureLevel?: number;
  readonly limits?: { readonly callsEnabled?: boolean };
}

/** The calls' idle chunk (its budget's pattern in scripts/measure-size.mjs). */
const CALLS_CHUNK = /^\/assets\/calls(\.lazy)?-[\w-]+\.js$/;

test('level 5 with a media node: the Welcome announces calls and the page loads their chunk once idle', async ({
  person,
}) => {
  const t = texts('tr');
  const ada = await person(PEOPLE_CALLS.announced, { node: 'test' });
  const { page } = ada;

  const welcomes: WelcomeJson[] = [];
  page.on('websocket', (socket) => {
    socket.on('framereceived', ({ payload }) => {
      if (typeof payload !== 'string') return;
      const frame = JSON.parse(payload) as { welcome?: WelcomeJson };
      if (frame.welcome !== undefined) welcomes.push(frame.welcome);
    });
  });

  // From a fresh load, with the listener above in place.
  await page.reload();
  await expect(page.getByRole('heading', { name: t.sidebar('listTitle') })).toBeVisible();
  await expect.poll(() => welcomes.length).toBeGreaterThan(0);
  expect(welcomes[0]?.featureLevel).toBe(5);
  expect(welcomes[0]?.limits?.callsEnabled).toBe(true);

  await expect
    .poll(
      () =>
        page.evaluate(
          (source) =>
            performance
              .getEntriesByType('resource')
              .some((entry) => new RegExp(source).test(new URL(entry.name).pathname)),
          CALLS_CHUNK.source,
        ),
      { timeout: 15_000 },
    )
    .toBe(true);
});
