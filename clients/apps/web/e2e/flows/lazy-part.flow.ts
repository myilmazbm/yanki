// Flow 9 (flows.md): after an upgrade the old lazy parts are gone (P17 (f)); a page loaded
// before it offers a reload when it needs one of them, and the reload brings the new version.
import { readdirSync, renameSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test } from './fixtures.ts';
import { textsOf } from './chat.ts';
import { PEOPLE } from './people.ts';

test('a missing lazy part after an upgrade: the reload offer', async ({ person, rig }) => {
  const ada = await person(PEOPLE.lazyPart);
  const t = textsOf(ada);
  const { page } = ada;
  await expect(page.getByRole('heading', { name: t.sidebar('listTitle') })).toBeVisible();

  // The new version is deployed: the settings part this page would load is no longer served
  // (with its precompressed copies).
  const assets = join(rig.webDir, 'assets');
  const part = readdirSync(assets).filter((name) =>
    /^settings\.lazy-.+\.js(\.br|\.gz)?$/.test(name),
  );
  expect(part.length).toBeGreaterThan(0);
  const away = (name: string) => join(assets, `${name}.away`);
  for (const name of part) renameSync(join(assets, name), away(name));
  try {
    await page.getByRole('link', { name: t.shell('navSettings') }).click();
    await expect(page.getByText(t.shell('chunkFailed'))).toBeVisible();
  } finally {
    for (const name of part) renameSync(away(name), join(assets, name));
  }

  // The reload loads the page again; the part is there.
  await page.getByRole('button', { name: t.shell('reload') }).click();
  await expect(page.getByRole('heading', { name: t.settingsPage('title') })).toBeVisible();
});
