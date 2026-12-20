// Flow A16 (flows.md): the storage upgrade with an open M3 tab, with the M3 build people used
// (rig/old-build.ts, `M3_COMMIT`; its local store is schema 2). The node serves the M3 build; the
// person's M3 tab holds a working day's state (a message waiting on a stalled connection, text in
// the field); then the node serves the M4 build, as after an upgrade, while the M3 tab keeps the
// code it loaded. A second tab opens the M4 build and takes the app over; its upgrade of the store
// to schema 3 does not wait for the M3 tab; the waiting message leaves once, from the M4 tab; the
// M3 tab sends nothing more; after a reload it is an M4 tab.
// What this flow pins of the M3 tab after the upgrade is what the M3 code does: it only says "open
// in another tab", and its "use here" fails and leaves no tab working until the M4 tab takes the app
// back. By the lead's decision of 2026-12-06 that is the accepted behaviour of M3 tabs (their code
// cannot change, they exist only in the pilot, the way out is one click or a reload); the newer tab
// does not take the app back by itself. From M4 on an older tab learns it is out of date before it
// takes the app (A17 and A18, outdated-tab.flow.ts).
import { cpSync, existsSync, readdirSync, readFileSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import type { BrowserContext, Page } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import {
  composer,
  expectGapless,
  messageRows,
  openFromList,
  send,
  serverHistory,
  startDirectChat,
  textsOf,
} from './chat.ts';
import { PEOPLE_UPGRADE_M3 } from './people.ts';
import { product } from './text.ts';

/** The entry script an `index.html` loads: tells which build a page runs. */
function entryOf(webDir: string): string {
  const match = /<script type="module" crossorigin src="([^"]+)"/.exec(
    readFileSync(join(webDir, 'index.html'), 'utf8'),
  );
  if (match?.[1] === undefined) throw new Error(`no entry script in ${webDir}`);
  return match[1];
}

/**
 * What the node serves becomes `from`'s build (the folder's contents replaced, as a deployment does).
 * A file the node is still sending to an open tab (an idle preload) or that the virus scanner reads
 * after the last copy cannot be deleted on Windows until that read closes it (EPERM: once in ten
 * constrained runs, and the flows after this one then ran against half a build): the removal waits
 * for that, as Node's `maxRetries` does for exactly these Windows codes, at most about 5 s.
 */
function serve(webDir: string, from: string): void {
  for (const name of readdirSync(webDir))
    rmSync(join(webDir, name), { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  cpSync(from, webDir, { recursive: true });
}

/** The entry script the page runs. */
function runningEntry(page: Page): Promise<string | null> {
  return page.locator('script[type="module"]').first().getAttribute('src');
}

/** The native version of the person's local store, as this browser holds it (0: none). */
function storeVersion(page: Page, userId: string): Promise<number> {
  return page.evaluate(
    async (name) => (await indexedDB.databases()).find((db) => db.name === name)?.version ?? 0,
    `yanki-chat-${userId}`,
  );
}

test('the storage upgrade with an open M3 tab', async ({ pair, rig }) => {
  test.setTimeout(150_000);
  if ('error' in rig.m3Web)
    throw new Error(`the M3 web build could not be made: ${rig.m3Web.error}`);
  const m3Web = rig.m3Web.dir;
  const m4Web = join(rig.runDir, 'web-m4');
  cpSync(rig.webDir, m4Web, { recursive: true });
  const m3Entry = entryOf(m3Web);
  const m4Entry = entryOf(m4Web);
  expect(m3Entry).not.toBe(m4Entry);
  const contexts: BrowserContext[] = [];
  try {
    // Before the upgrade: the node serves the M3 build.
    serve(rig.webDir, m3Web);
    const [ada, can] = await pair(PEOPLE_UPGRADE_M3.m3Tab, { cuttable: true });
    contexts.push(ada.context, can.context);
    const t = textsOf(ada);
    const m3Tab = ada.page;
    expect(await runningEntry(m3Tab)).toBe(m3Entry);
    const conversationId = await startDirectChat(m3Tab, t, can.displayName);
    await send(m3Tab, t, 'M3 sekmesinden');
    await expect(messageRows(m3Tab, t, 'M3 sekmesinden')).toContainText(t.timeline('sent'));
    // The M3 code keeps its store at schema 2 (native 20).
    expect(await storeVersion(m3Tab, ada.userId)).toBe(20);

    // A working day: the connection stalls (nothing passes either way) with a message on its way,
    // and the person has started the next one.
    ada.hold();
    await send(m3Tab, t, 'yolda kalan');
    await expect(messageRows(m3Tab, t, 'yolda kalan')).toBeVisible();
    await expect(messageRows(m3Tab, t, 'yolda kalan')).not.toContainText(t.timeline('sent'));
    expect(ada.openSockets(m3Tab)).toBe(1);
    await composer(m3Tab, t).fill('yazılmakta olan');

    // The upgrade: the node now serves the M4 build; the M3 tab keeps the code it loaded.
    serve(rig.webDir, m4Web);
    const m4Tab = await ada.newTab(`/chat/${conversationId}`);
    expect(await runningEntry(m4Tab)).toBe(m4Entry);
    expect(await runningEntry(m3Tab)).toBe(m3Entry);
    // One active tab (T13): the M4 tab waits; the M3 tab still works and its store is untouched.
    const otherTab = (page: Page) =>
      page.getByRole('heading', { name: t.shell('otherTabTitle', product) });
    await expect(otherTab(m4Tab)).toBeVisible();
    await expect(composer(m3Tab, t)).toBeEditable();
    expect(await storeVersion(m4Tab, ada.userId)).toBe(20);

    // "Use here" in the M4 tab: the M3 tab gives the app up; the M4 tab upgrades the store and
    // comes up with the conversation, the waiting message and the text that was in the field.
    await m4Tab.getByRole('button', { name: t.shell('useHere') }).click();
    await expect(otherTab(m3Tab)).toBeVisible();
    await expect(composer(m4Tab, t)).toBeEditable();
    expect(await storeVersion(m4Tab, ada.userId)).toBe(30);
    await expect(composer(m4Tab, t)).toHaveValue('yazılmakta olan');
    await expect(messageRows(m4Tab, t, 'yolda kalan')).toBeVisible();

    // The M3 tab's socket closed with its engine: the frame it sent on it while the connection
    // stalled is dropped by the rig, so the copy that reaches the node is the M4 tab's.
    await expect.poll(() => ada.openSockets(m3Tab)).toBe(0);
    // The connection comes back: the M4 tab sends the waiting message, once.
    await ada.restore();
    await expect(messageRows(m4Tab, t, 'yolda kalan')).toContainText(t.timeline('sent'));
    await expect(messageRows(m4Tab, t, 'M3 sekmesinden')).toContainText(t.timeline('sent'));
    await openFromList(can.page, t, ada.displayName);
    await expect(messageRows(can.page, t, 'yolda kalan')).toHaveCount(1);
    const history = await serverHistory(can.api, conversationId);
    expectGapless(history);
    expect(history.map((message) => message.body)).toEqual(['M3 sekmesinden', 'yolda kalan']);

    // The M3 tab cannot take the app back: its code cannot open a schema-3 store. It says it could
    // not open here and sends nothing (see the header: accepted for M3 tabs by the lead's decision).
    // Its attempt took the app from the M4 tab, which now says "open in another tab" too; no tab
    // works until the M4 tab's "use here" takes the app back while the M3 tab is still open.
    await m3Tab.getByRole('button', { name: t.shell('useHere') }).click();
    await expect(m3Tab.getByText(t.data('takeoverFailed', product))).toBeVisible();
    await expect(otherTab(m3Tab)).toBeVisible();
    await expect(otherTab(m4Tab)).toBeVisible();
    expect(await storeVersion(m3Tab, ada.userId)).toBe(30);
    await m4Tab.getByRole('button', { name: t.shell('useHere') }).click();
    await expect(composer(m4Tab, t)).toBeEditable();
    await expect(otherTab(m3Tab)).toBeVisible();
    // The reload loads the M4 build, which opens the store once it takes the app over.
    await m3Tab.reload();
    expect(await runningEntry(m3Tab)).toBe(m4Entry);
    await expect(otherTab(m3Tab)).toBeVisible();
    await m3Tab.getByRole('button', { name: t.shell('useHere') }).click();
    await expect(composer(m3Tab, t)).toBeEditable();
    await expect(otherTab(m4Tab)).toBeVisible();
    await expect(messageRows(m3Tab, t, 'yolda kalan')).toContainText(t.timeline('sent'));
    await expect(composer(m3Tab, t)).toHaveValue('yazılmakta olan');
    const after = await serverHistory(can.api, conversationId);
    expect(after.map((message) => message.body)).toEqual(['M3 sekmesinden', 'yolda kalan']);
  } finally {
    // The flows after this one get the M4 build again. The tabs go first: the reloaded tab is
    // still loading the build (its lazy parts' idle preloads), and a file the node is sending
    // cannot be removed; at the lowest priority the browser read it for longer than the removal
    // waits (twice in ten constrained runs, and the flow after this one then met half a build).
    for (const context of contexts) await context.close();
    if (existsSync(m4Web)) {
      serve(rig.webDir, m4Web);
      rmSync(m4Web, { recursive: true, force: true });
    }
  }
});
