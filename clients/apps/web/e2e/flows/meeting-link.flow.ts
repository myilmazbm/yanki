// Flow B21 (flows.md): a meeting's link opened where meetings do not exist (P43 d). The flows' node
// has no media node, so calls are not announced to it: the person is told once, in a sentence;
// the stored link (its secret with it) is gone from the tab; the address is the app's own; and no
// request of the page, no console line and no address the page shows carried the secret
// (docs/protocol.md "Toplantılar": the secret lives in the address's fragment). No call is started
// and no device is opened.
import { createTranslator } from '@yanki/i18n';
import { unavailableMessages } from '../../src/features/calls/meeting/unavailable/messages.ts';
import { expect, test } from './fixtures.ts';
import { PEOPLE_MEETING } from './people.ts';

const CALL = '0193a2b4-0000-7000-8000-0000000000f1';
/** Made for this flow; any value does: the node is never asked to join. */
const SECRET = 'Zmxvdy1zZWNyZXQtb2YtYS1tZWV0aW5nLWxpbmstYjIx';

test("a meeting's link where meetings do not exist: said once, removed, and its secret sent nowhere", async ({
  person,
}) => {
  const ada = await person(PEOPLE_MEETING.unavailable);
  const t = createTranslator(unavailableMessages, ada.locale);
  const { page, context } = ada;

  // Everything the browser sends from now on, and every console line.
  const carried: string[] = [];
  const read: Promise<void>[] = [];
  context.on('request', (request) => {
    read.push(
      request.allHeaders().then((headers) => {
        const sent = [request.url(), JSON.stringify(headers), request.postData() ?? ''].join('\n');
        if (sent.includes(SECRET)) carried.push(`${request.method()} ${request.url()}`);
      }),
    );
  });
  page.on('console', (message) => {
    if (message.text().includes(SECRET)) carried.push(`console: ${message.type()}`);
  });

  // The link as a mail would open it, in this tab.
  await page.goto(`/meet/${CALL}#${SECRET}`);

  const notice = page.locator('[data-meeting-unavailable]');
  await expect(notice).toHaveText(t('meetingsUnavailable'));
  await expect(notice).toHaveCount(1);
  await expect
    .poll(() => page.evaluate(() => window.sessionStorage.getItem('yanki.meet')))
    .toBeNull();
  // The app's own address: no path, query or fragment of the link is left in it.
  const address = new URL(page.url());
  expect(address.pathname).toBe('/chat');
  expect(address.search).toBe('');
  expect(address.hash).toBe('');
  expect(await page.evaluate(() => JSON.stringify(window.history.state))).not.toContain(SECRET);

  await Promise.all(read);
  expect(carried, 'nothing carried the secret').toEqual([]);
});
