// Flow 3 (flows.md): one person loses the connection, first in the middle of a send (the message
// reached the node, its acknowledgement did not), then writes while cut off; the other writes
// meanwhile. After the reconnect both screens and the server hold every message exactly once, in
// the server's order.
import { expect, test } from './fixtures.ts';
import {
  expectGapless,
  messageRows,
  openFromList,
  send,
  serverHistory,
  shownBodies,
  startDirectChat,
  textsOf,
} from './chat.ts';
import { PEOPLE } from './people.ts';

test('cut and reconnect: nothing lost, nothing twice', async ({ pair }) => {
  const [ada, can] = await pair(PEOPLE.reconnect, { cuttable: true });
  const t = textsOf(ada);
  const conversationId = await startDirectChat(ada.page, t, can.displayName);
  await send(ada.page, t, 'bağlantı öncesi');
  await openFromList(can.page, t, ada.displayName);
  await expect(messageRows(can.page, t, 'bağlantı öncesi')).toHaveCount(1);

  // The network fails mid-send: the message reaches the node, its acknowledgement does not.
  ada.deafen();
  await send(ada.page, t, 'yanıtı kaybolan');
  await expect.poll(async () => (await serverHistory(can.api, conversationId)).length).toBe(2);
  await expect(messageRows(ada.page, t, 'yanıtı kaybolan')).not.toContainText(t.timeline('sent'));

  // Ada is cut off: the app says so, and what she writes waits.
  expect(ada.openSockets()).toBe(1);
  await ada.cut();
  await expect.poll(() => ada.openSockets()).toBe(0);
  await expect(ada.page.getByRole('status').filter({ hasText: t.shell('offline') })).toBeVisible();
  const fromAda = ['kesikken 1', 'kesikken 2', 'kesikken 3'];
  for (const body of fromAda) await send(ada.page, t, body);
  for (const body of fromAda)
    await expect(messageRows(ada.page, t, body)).toContainText(t.timeline('pendingOffline'));

  // Can writes meanwhile; the server has his messages, Ada's screen does not (the cut is real).
  const fromCan = ['sen yokken 1', 'sen yokken 2', 'sen yokken 3'];
  for (const body of fromCan) await send(can.page, t, body);
  await expect.poll(async () => (await serverHistory(can.api, conversationId)).length).toBe(5);
  for (const body of fromCan) await expect(messageRows(ada.page, t, body)).toHaveCount(0);

  // Back online: everything arrives once, in the server's order, on both screens.
  await ada.restore();
  await expect.poll(() => ada.openSockets()).toBe(1);
  const expected = ['bağlantı öncesi', 'yanıtı kaybolan', ...fromCan, ...fromAda];
  await expect.poll(() => shownBodies(ada.page, t)).toEqual(expected);
  await expect.poll(() => shownBodies(can.page, t)).toEqual(expected);
  for (const body of ['yanıtı kaybolan', ...fromAda])
    await expect(messageRows(ada.page, t, body)).toContainText(t.timeline('sent'));

  const history = await serverHistory(ada.api, conversationId);
  expectGapless(history);
  expect(history.map((message) => message.body)).toEqual(expected);
});
