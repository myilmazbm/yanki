// Flow 5 (flows.md): a newer version upgrades the local store while a tab of the old version is
// still open. The newer version's open stands in as a raw IndexedDB open at a higher version from
// a page of the same origin (one build exists; docs: e2e/flows.md, "what this flow cannot do").
// The upgrade must not wait for the old tab, and the old tab must not go on as if nothing
// happened: what the person writes there afterwards is neither shown as sent nor sent.
import { expect, test } from './fixtures.ts';
import { composer, messageRows, send, serverHistory, startDirectChat, textsOf } from './chat.ts';
import { PEOPLE } from './people.ts';

/** The next schema of the local store: Dexie stores schema n as native version n x 10. */
const NEXT_NATIVE_VERSION = 30;

test('a storage upgrade while an old tab is open', async ({ pair }) => {
  const [ada, can] = await pair(PEOPLE.upgrade);
  const t = textsOf(ada);
  const conversationId = await startDirectChat(ada.page, t, can.displayName);
  await send(ada.page, t, 'yükseltmeden önce');
  await expect(messageRows(ada.page, t, 'yükseltmeden önce')).toContainText(t.timeline('sent'));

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

  // The old tab: a message written now is not queued and not sent behind the person's back;
  // the text stays in the field and the field says it was not queued. (Whether the old tab should
  // offer a reload instead is an open question of this package's report.)
  const field = composer(ada.page, t);
  await field.fill('yükseltmeden sonra');
  await field.press('Enter');
  await expect(ada.page.getByText(t.composer('notQueued'))).toBeVisible();
  await expect(field).toHaveValue('yükseltmeden sonra');
  await expect(messageRows(ada.page, t, 'yükseltmeden sonra')).toHaveCount(0);
  const history = await serverHistory(can.api, conversationId);
  expect(history.map((message) => message.body)).toEqual(['yükseltmeden önce']);
});
