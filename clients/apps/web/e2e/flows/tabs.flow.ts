// Flow 4 (flows.md): one active tab (T13). A second tab of the same profile waits; "use here"
// moves the app to it while a send is still pending, and the pending send leaves exactly once,
// from the new tab.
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
import { PEOPLE } from './people.ts';
import { product } from './text.ts';

test('second tab waits; taking over with a pending send sends it once', async ({ pair }) => {
  const [ada, can] = await pair(PEOPLE.tabs, { cuttable: true });
  const t = textsOf(ada);
  const conversationId = await startDirectChat(ada.page, t, can.displayName);
  await send(ada.page, t, 'ilk sekmeden');

  // A second tab of the same browser profile shows the "open in another tab" screen.
  const second = await ada.newTab(`/chat/${conversationId}`);
  const otherTab = (page: typeof second) =>
    page.getByRole('heading', { name: t.shell('otherTabTitle', product) });
  await expect(otherTab(second)).toBeVisible();
  await expect(composer(ada.page, t)).toBeEnabled();

  // A send left pending in the first tab (no connection), then the second tab takes over.
  await ada.cut();
  await send(ada.page, t, 'devralmada bekleyen');
  await expect(messageRows(ada.page, t, 'devralmada bekleyen')).toContainText(
    t.timeline('pendingOffline'),
  );
  await second.getByRole('button', { name: t.shell('useHere') }).click();
  await expect(otherTab(ada.page)).toBeVisible();
  await expect(messageRows(second, t, 'devralmada bekleyen')).toBeVisible();

  // The connection is back: the new tab sends it, once.
  await ada.restore();
  await expect(messageRows(second, t, 'devralmada bekleyen')).not.toContainText(
    t.timeline('pendingOffline'),
  );
  await openFromList(can.page, t, ada.displayName);
  await expect(messageRows(can.page, t, 'devralmada bekleyen')).toHaveCount(1);
  const history = await serverHistory(can.api, conversationId);
  expectGapless(history);
  expect(history.map((message) => message.body)).toEqual(['ilk sekmeden', 'devralmada bekleyen']);
});
