// Flow B6 (flows.md): a person mentioned in a channel through the @ picker sees the mark in the
// list and an item in Activity; opening it from there goes to the message and clears the mark,
// on the server too. "Everyone" is offered in a channel, never in a direct conversation.
import { expect, test } from './fixtures.ts';
import {
  chatList,
  composer,
  messageRows,
  openConversation,
  send,
  serverHistory,
  startDirectChat,
  textsOf,
} from './chat.ts';
import { PEOPLE_M } from './people.ts';
import { channelByApi } from './teams.ts';

test('mention: the @ picker, the mark, Activity, cleared on reading', async ({ pair }) => {
  const [ada, can] = await pair(PEOPLE_M.mention);
  const t = textsOf(ada);
  const channelId = await channelByApi(ada, [can], 'Merkez Ekibi', 'bilgi');
  await openConversation(ada.page, t, channelId);
  await send(ada.page, t, 'Günaydın');
  await expect(messageRows(ada.page, t, 'Günaydın')).toContainText(t.timeline('sent'));

  // Ada mentions Can through the picker; "everyone" is offered here too (she owns the channel).
  const field = composer(ada.page, t);
  await field.fill('');
  await field.pressSequentially('@');
  const picker = ada.page.getByRole('listbox', { name: t.composerParts('mentionListLabel') });
  await expect(
    picker.getByRole('option', { name: t.composerParts('everyoneDetail') }),
  ).toBeVisible();
  await field.pressSequentially(can.displayName);
  await picker.getByRole('option', { name: can.displayName }).click();
  await field.pressSequentially('notlara bakar mısın?');
  await field.press('Enter');
  await expect(messageRows(ada.page, t, 'notlara bakar mısın?')).toContainText(
    `@${can.displayName}`,
  );

  // Can, elsewhere: the list marks the channel, Activity has the item.
  const row = chatList(can.page, t).getByRole('link', { name: 'bilgi' });
  await expect(row).toContainText(t.sidebar('mentioned'));
  await can.page.getByRole('link', { name: t.shell('navActivity'), exact: true }).click();
  const item = can.page
    .getByRole('list', { name: t.activity('listLabel') })
    .getByRole('link')
    .filter({ hasText: ada.displayName });
  await expect(item).toHaveCount(1);
  await item.click();
  await expect(can.page).toHaveURL(new RegExp(`/chat/${channelId}`));
  await expect(messageRows(can.page, t, 'notlara bakar mısın?')).toBeVisible();
  await expect(messageRows(can.page, t, 'notlara bakar mısın?')).toHaveAccessibleName(
    new RegExp(`, ${t.timeline('mentionsYou')}(,|$)`),
  );

  // Read: the mark goes, and the server's count is 0.
  await expect(chatList(can.page, t).getByRole('link', { name: 'bilgi' })).not.toContainText(
    t.sidebar('mentioned'),
  );
  await expect
    .poll(async () => {
      const sync = await can.api.get<{ conversations: { id: string; mentionCount?: number }[] }>(
        '/api/v1/sync',
      );
      return sync.conversations.find((entry) => entry.id === channelId)?.mentionCount ?? 0;
    })
    .toBe(0);
  const stored = (await serverHistory(can.api, channelId)).at(-1) as
    { mentions?: { userIds?: string[] } } | undefined;
  expect(stored?.mentions?.userIds).toEqual([can.userId]);

  // The pilot's case (docs/m3-pilot.md §5, #14). More is written after the mention; Can opens it
  // again from Activity, so the timeline shows it above the floating "newest messages" button.
  // Can answers with a mention picked with the pointer ("everyone": of the picker's two options
  // the one that lies over that button here): the button goes when the send takes the list to the
  // newest, and the new row is drawn under the resting pointer. A move inside the row shows its
  // actions (in Edge and Chrome they stayed hidden until the pointer left the row).
  for (let index = 1; index <= 25; index += 1) {
    await composer(ada.page, t).fill(`ara not ${String(index)}`);
    await composer(ada.page, t).press('Enter');
  }
  await expect(messageRows(can.page, t, 'ara not 25')).toBeVisible();
  await can.page.getByRole('link', { name: t.shell('navActivity'), exact: true }).click();
  await item.click();
  await expect(messageRows(can.page, t, 'notlara bakar mısın?')).toBeVisible();
  const jump = can.page.getByRole('button', {
    name: t.timeline('newMessagesButton', { count: 0 }),
  });
  await expect(jump).toBeVisible();
  const canField = composer(can.page, t);
  await canField.click();
  await canField.pressSequentially('@');
  const canPicker = can.page.getByRole('listbox', { name: t.composerParts('mentionListLabel') });
  const everyone = canPicker.getByRole('option', { name: t.composerParts('everyoneDetail') });
  // The step's precondition, checked so that it cannot be lost unnoticed (picker, button or
  // viewport moved): the point the click rests on, the option's centre, lies over the button.
  await expect(everyone).toBeVisible();
  await expect(jump).toBeVisible();
  const option = await everyone.boundingBox();
  const button = await jump.boundingBox();
  const rest =
    option === null ? null : { x: option.x + option.width / 2, y: option.y + option.height / 2 };
  expect(
    rest !== null &&
      button !== null &&
      rest.x >= button.x &&
      rest.x <= button.x + button.width &&
      rest.y >= button.y &&
      rest.y <= button.y + button.height,
    `the "everyone" option's centre ${JSON.stringify(rest)} lies over the newest-messages button ${JSON.stringify(button)}`,
  ).toBe(true);
  await everyone.click();
  await canField.pressSequentially('hemen bakıyorum');
  await canField.press('Enter');
  const answer = messageRows(can.page, t, 'hemen bakıyorum');
  await expect(answer).toContainText(t.timeline('sent'));
  await answer.hover();
  await expect(answer.getByRole('group', { name: t.actions('actionsLabel') })).toBeVisible();

  // In a direct conversation the picker never offers "everyone".
  await startDirectChat(ada.page, t, can.displayName);
  await composer(ada.page, t).pressSequentially('@');
  await expect(picker.getByRole('option').first()).toBeVisible();
  await expect(picker.getByRole('option', { name: t.composerParts('everyoneDetail') })).toHaveCount(
    0,
  );
});
