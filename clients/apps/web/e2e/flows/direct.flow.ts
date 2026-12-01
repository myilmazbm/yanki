// Flow 2 (flows.md): two people, a direct conversation started from "New chat", messages both
// ways live, the message format drawn safely, and the server holding each message once.
import { expect, test } from './fixtures.ts';
import {
  chatList,
  expectGapless,
  messageRows,
  openFromList,
  send,
  serverHistory,
  startDirectChat,
  textsOf,
  timeline,
} from './chat.ts';
import { PEOPLE } from './people.ts';
import type { Texts } from './text.ts';

/** Any "<n> unread message(s)" text of the list, whatever the number. */
function unreadText(t: Texts): RegExp {
  const escape = (text: string) => text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const forms = [1, 2].map((count) =>
    escape(t.sidebar('unread', { count })).replace(String(count), '\\d+'),
  );
  return new RegExp(forms.join('|'));
}

test('direct conversation: start, write both ways, format drawn safely', async ({ pair }) => {
  const [ada, can] = await pair(PEOPLE.dm);
  const t = textsOf(ada);

  const conversationId = await startDirectChat(ada.page, t, can.displayName);
  const plain = 'Merhaba, yarınki görüşme saat 10:00 mı?';
  const formatted =
    '**kalın** ve [belge](https://docs.corp.example/plan) ve [tıkla](javascript:alert(1)) <img src=x onerror=alert(1)>';
  await send(ada.page, t, plain);
  await send(ada.page, t, formatted);

  // The other person: the conversation arrives in the list, unread, and opens.
  const row = chatList(can.page, t).getByRole('link', { name: ada.displayName });
  await expect(row).toContainText(t.sidebar('unread', { count: 2 }));
  await openFromList(can.page, t, ada.displayName);
  await expect(messageRows(can.page, t, plain)).toHaveCount(1);
  const drawn = timeline(can.page, t).getByRole('article').last();
  await expect(drawn.locator('strong', { hasText: 'kalın' })).toBeVisible();
  await expect(drawn.getByRole('link', { name: 'belge' })).toHaveAttribute(
    'href',
    'https://docs.corp.example/plan',
  );
  // A script link is not a link, and markup is text.
  await expect(drawn.getByRole('link', { name: 'tıkla' })).toHaveCount(0);
  await expect(drawn.locator('img')).toHaveCount(0);
  await expect(drawn).toContainText('<img src=x onerror=alert(1)>');

  const reply = 'Evet, 10:00 uygun.';
  await send(can.page, t, reply);
  await expect(messageRows(ada.page, t, reply)).toHaveCount(1);
  // Read: the row carries no unread count at all, and the server's read cursor is at the end.
  await expect(
    chatList(can.page, t).getByRole('link', { name: ada.displayName }),
  ).not.toContainText(unreadText(t));
  await expect
    .poll(async () => {
      const sync = await can.api.get<{
        conversations: { id: string; lastSeq: string; lastReadSeq: string }[];
      }>('/api/v1/sync');
      const state = sync.conversations.find((entry) => entry.id === conversationId);
      return state === undefined ? null : state.lastReadSeq === state.lastSeq;
    })
    .toBe(true);

  // The server holds the three messages once each, in order.
  const history = await serverHistory(ada.api, conversationId);
  expectGapless(history);
  expect(history.map((message) => [message.senderId, message.body])).toEqual([
    [ada.userId, plain],
    [ada.userId, formatted],
    [can.userId, reply],
  ]);
});
