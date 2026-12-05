// Flow 5 (flows.md): a newer version upgrades the local store while a tab of the old version is
// still open. The newer version's open stands in as a raw IndexedDB open at a higher version from
// a page of the same origin (one build exists; docs: e2e/flows.md, "what this flow cannot do").
// The upgrade must not wait for the old tab; the old tab says it is out of date and offers the
// reload, and what the person writes there afterwards is neither queued nor sent.
import { expect, test } from './fixtures.ts';
import { composer, messageRows, send, serverHistory, startDirectChat, textsOf } from './chat.ts';
import { PEOPLE } from './people.ts';
import { product } from './text.ts';

/**
 * The next schema of the local store: Dexie stores schema n as native version n x 10, and the store's
 * schema today is 3 (`STORAGE_SCHEMA_VERSION` in `@yanki/core`, raised for M4's attachments). This number
 * must stay above the current schema's native version, or the open below is no upgrade and the old tab is
 * never asked to close: raise it together with the schema.
 */
const NEXT_NATIVE_VERSION = 40;

test('a storage upgrade while an old tab is open', async ({ pair }) => {
  const [ada, can] = await pair(PEOPLE.upgrade);
  const t = textsOf(ada);
  const conversationId = await startDirectChat(ada.page, t, can.displayName);
  await send(ada.page, t, 'yükseltmeden önce');
  await expect(messageRows(ada.page, t, 'yükseltmeden önce')).toContainText(t.timeline('sent'));
  // Something typed and not sent yet when the new version arrives.
  await composer(ada.page, t).fill('yükseltmeden sonra');

  // The newer version opens the store at its schema, from another page of the same origin.
  const newer = await ada.context.newPage();
  await newer.goto('/healthz');
  const outcome = await newer.evaluate(
    ([name, version]) =>
      new Promise<string>((resolve) => {
        const request = indexedDB.open(name, version);
        const timer = setTimeout(() => {
          resolve('timeout');
        }, 10_000);
        request.onblocked = () => {
          resolve('blocked');
        };
        request.onupgradeneeded = () => undefined;
        request.onsuccess = () => {
          clearTimeout(timer);
          request.result.close();
          resolve('upgraded');
        };
        request.onerror = () => {
          resolve(`error ${request.error?.name ?? ''}`);
        };
      }),
    [`yanki-chat-${ada.userId}`, NEXT_NATIVE_VERSION] as const,
  );
  expect(outcome, 'the old tab closes its store on the upgrade request').toBe('upgraded');

  // The old tab says it is out of date and offers the reload; its field keeps the text, is
  // read-only and says to reload; Enter there sends nothing.
  const outdated = ada.page.getByText(t.data('outdated', product));
  await expect(outdated).toBeVisible();
  const field = composer(ada.page, t);
  await expect(field).toHaveValue('yükseltmeden sonra');
  await expect(field).not.toBeEditable();
  await expect(field).toHaveAttribute('placeholder', t.composer('outdated'));
  await field.focus();
  await field.press('Enter');
  await expect(messageRows(ada.page, t, 'yükseltmeden sonra')).toHaveCount(0);

  // Nothing of it was queued in the store the new version now holds (the upgrade kept its tables).
  const queued = await newer.evaluate(
    (name) =>
      new Promise<string[]>((resolve, reject) => {
        const request = indexedDB.open(name);
        request.onsuccess = () => {
          const db = request.result;
          const read = db.transaction('outbox').objectStore('outbox').getAll();
          read.onsuccess = () => {
            db.close();
            resolve(read.result.map((row: { body?: string }) => row.body ?? ''));
          };
          read.onerror = () => {
            reject(new Error('outbox read failed'));
          };
        };
        request.onerror = () => {
          reject(new Error('open failed'));
        };
      }),
    `yanki-chat-${ada.userId}`,
  );
  expect(queued).not.toContain('yükseltmeden sonra');

  // This simulation's new version keeps no local data (it only stands for the schema change):
  // the reloaded tab starts from the server and connects; by then a send the old tab had made
  // would be on the server.
  await newer.evaluate(
    (name) =>
      new Promise<void>((resolve, reject) => {
        const request = indexedDB.deleteDatabase(name);
        request.onsuccess = () => {
          resolve();
        };
        request.onerror = () => {
          reject(new Error('delete failed'));
        };
      }),
    `yanki-chat-${ada.userId}`,
  );
  await Promise.all([
    ada.page.waitForEvent('load'),
    ada.page.getByRole('button', { name: t.data('reload') }).click(),
  ]);
  await expect(outdated).toHaveCount(0);
  await expect(messageRows(ada.page, t, 'yükseltmeden önce')).toBeVisible();
  await expect(composer(ada.page, t)).toBeEditable();
  await expect
    .poll(async () => (await serverHistory(can.api, conversationId)).map((m) => m.body))
    .toEqual(['yükseltmeden önce']);
  await expect(messageRows(ada.page, t, 'yükseltmeden sonra')).toHaveCount(0);
});
