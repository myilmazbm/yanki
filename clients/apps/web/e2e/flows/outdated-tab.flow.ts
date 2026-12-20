// Flows A17 and A18 (flows.md): a tab of an older version, M4's own code on the day of the next
// upgrade (the lead's decision of 2026-12-06). It learns it is out of date before it takes the app
// from a working tab, and says so with the reload.
// The newer version is imitated as in A5 (flows.md, "A5, A16 ve A17–A18"), at the next schema:
// - "use here" (A17): the pressing tab sees the store on disk as the next version leaves it (its
//   `indexedDB.databases()` answers the next schema's native version for the store); the working
//   tab runs on the real store. That answer is all "use here" reads before it asks.
// - the hand-over (A18): a page of the same origin does what the next version's "use here" does: it
//   queues for the tab lock and asks the holder, naming the next schema.
import type { Page } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import {
  composer,
  messageRows,
  openFromList,
  send,
  serverHistory,
  startDirectChat,
  textsOf,
} from './chat.ts';
import { PEOPLE_OUTDATED_TAB } from './people.ts';
import { product } from './text.ts';

/**
 * The next schema of the local store and its native IndexedDB version (Dexie keeps schema n at n x 10;
 * today's is 3, `STORAGE_SCHEMA_VERSION` in `@yanki/core`): raise them with the schema, as A5's.
 */
const NEXT_SCHEMA = 4;
const NEXT_NATIVE_VERSION = NEXT_SCHEMA * 10;

/** What the page's other listeners on the tabs' channel heard (installed by `listen`). */
function heard(page: Page): Promise<unknown[]> {
  return page.evaluate(() => (window as unknown as { __heard: unknown[] }).__heard);
}

/** Another listener on the tabs' channel in `page`: it hears every tab's requests to this one. */
async function listen(page: Page): Promise<void> {
  await page.evaluate(() => {
    const target = window as unknown as { __heard: unknown[]; __channel: BroadcastChannel };
    target.__heard = [];
    target.__channel = new BroadcastChannel('yanki.tabs');
    target.__channel.onmessage = (event) => {
      target.__heard.push(event.data);
    };
  });
}

test('a tab of an older version: "use here" leaves the working tab alone', async ({ pair }) => {
  const [ada, can] = await pair(PEOPLE_OUTDATED_TAB.useHere);
  const t = textsOf(ada);
  const working = ada.page;
  const conversationId = await startDirectChat(working, t, can.displayName);
  await send(working, t, 'çalışan sekmeden');
  await expect(messageRows(working, t, 'çalışan sekmeden')).toContainText(t.timeline('sent'));
  await listen(working);

  // The older tab: the store on disk is at the next schema as far as it can see.
  const older = await ada.context.newPage();
  await older.addInitScript(
    ([name, version]) => {
      const original = indexedDB.databases.bind(indexedDB);
      indexedDB.databases = async () =>
        (await original()).map((info) => (info.name === name ? { ...info, version } : info));
    },
    [`yanki-chat-${ada.userId}`, NEXT_NATIVE_VERSION] as const,
  );
  await older.goto(`/chat/${conversationId}`);
  await expect(
    older.getByRole('heading', { name: t.shell('otherTabTitle', product) }),
  ).toBeVisible();
  await older.getByRole('button', { name: t.shell('useHere') }).click();

  // It says it is out of date and offers the reload instead of "use here".
  await expect(older.getByRole('heading', { name: t.data('outdatedTitle') })).toBeVisible();
  await expect(older.getByText(t.data('outdatedTab', product))).toBeVisible();
  await expect(older.getByRole('button', { name: t.shell('useHere') })).toHaveCount(0);

  // The working tab was asked nothing and keeps working: a message from it arrives.
  expect(await heard(working)).toEqual([]);
  await expect(composer(working, t)).toBeEditable();
  expect(ada.openSockets(working)).toBe(1);
  await send(working, t, 'hâlâ çalışıyor');
  await expect(messageRows(working, t, 'hâlâ çalışıyor')).toContainText(t.timeline('sent'));
  await openFromList(can.page, t, ada.displayName);
  await expect(messageRows(can.page, t, 'hâlâ çalışıyor')).toHaveCount(1);
  expect((await serverHistory(can.api, conversationId)).map((m) => m.body)).toEqual([
    'çalışan sekmeden',
    'hâlâ çalışıyor',
  ]);
  expect(await heard(working)).toEqual([]);

  // The reload is the page's own: it loads again (with the imitation still in place it can only
  // show the other-tab screen, the working tab being active).
  await Promise.all([
    older.waitForEvent('load'),
    older.getByRole('button', { name: t.data('reload') }).click(),
  ]);
  await expect(
    older.getByRole('heading', { name: t.shell('otherTabTitle', product) }),
  ).toBeVisible();
  await expect(composer(working, t)).toBeEditable();
});

test('a tab of an older version: handing the app to a newer tab, it says it is out of date', async ({
  person,
}) => {
  const ada = await person(PEOPLE_OUTDATED_TAB.handOver);
  const t = textsOf(ada);
  const active = ada.page;
  await expect(active.getByRole('heading', { name: t.sidebar('listTitle') })).toBeVisible();
  // The list is drawn once the store is open; the socket follows the connection's token request,
  // so its count is waited for, not read (it was 0 in one of three whole runs).
  await expect.poll(() => ada.openSockets(active)).toBe(1);

  // The newer tab's "use here": it queues for the lock and asks, naming its schema.
  const newer = await ada.context.newPage();
  await newer.goto('/healthz');
  await newer.evaluate((schema) => {
    const target = window as unknown as { __granted: boolean; __letGo: () => void };
    target.__granted = false;
    void navigator.locks.request(
      'yanki.active-tab',
      () =>
        new Promise<void>((resolve) => {
          target.__granted = true;
          target.__letGo = resolve;
        }),
    );
    new BroadcastChannel('yanki.tabs').postMessage({
      type: 'yanki.release',
      from: 'next-version',
      schema,
    });
  }, NEXT_SCHEMA);

  // The active tab hands over (engine stopped, lock released) and says it is out of date.
  await expect(active.getByRole('heading', { name: t.data('outdatedTitle') })).toBeVisible();
  await expect(active.getByRole('button', { name: t.shell('useHere') })).toHaveCount(0);
  await expect
    .poll(() => newer.evaluate(() => (window as unknown as { __granted: boolean }).__granted))
    .toBe(true);
  await expect.poll(() => ada.openSockets(active)).toBe(0);

  // The newer tab goes; the reload brings the app back in this tab.
  await newer.evaluate(() => {
    (window as unknown as { __letGo: () => void }).__letGo();
  });
  await Promise.all([
    active.waitForEvent('load'),
    active.getByRole('button', { name: t.data('reload') }).click(),
  ]);
  await expect(active.getByRole('heading', { name: t.sidebar('listTitle') })).toBeVisible();
  await expect(active.getByRole('heading', { name: t.data('outdatedTitle') })).toHaveCount(0);
});
