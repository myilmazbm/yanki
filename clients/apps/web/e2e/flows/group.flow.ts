// Flow B17 (flows.md, P20 (ge)): a group's details from its header: the members, a person added
// through the picker (who then sees the group), and a member who leaves (the group goes from their
// list, the others see one member fewer). The server's member list agrees each time.
import { randomUUID } from 'node:crypto';
import { expect, test } from './fixtures.ts';
import { chatList, composer, openConversation, textsOf } from './chat.ts';
import { PEOPLE_N } from './people.ts';

test('group details: a member is added, another leaves', async ({ person }) => {
  const [ownerOrdinal, memberOrdinal, addedOrdinal] = PEOPLE_N.group;
  const ada = await person(ownerOrdinal);
  const can = await person(memberOrdinal);
  const dan = await person(addedOrdinal);
  const t = textsOf(ada);
  const created = await ada.api.post<{ conversation: { id: string } }>(
    '/api/v1/conversations/group',
    { requestId: randomUUID(), memberUserIds: [can.userId], title: 'Sevkiyat grubu' },
  );
  const groupId = created.conversation.id;
  const members = async () =>
    (
      await ada.api.get<{ members: { userId: string }[] }>(
        `/api/v1/conversations/${groupId}/members`,
      )
    ).members
      .map((member) => member.userId)
      .sort();

  // Ada opens the details from the group's header and adds Dan.
  await openConversation(ada.page, t, groupId);
  await ada.page.getByRole('button', { name: t.timeline('groupDetails') }).click();
  const details = ada.page.getByRole('dialog', {
    name: t.people('groupTitle', { name: 'Sevkiyat grubu' }),
  });
  const list = details.getByRole('list', {
    name: t.people('groupMembersOf', { name: 'Sevkiyat grubu' }),
  });
  await expect(list.getByText(can.displayName)).toBeVisible();
  await details.getByRole('button', { name: t.people('groupAdd') }).click();
  const adding = ada.page.getByRole('dialog', { name: t.people('groupAddTitle') });
  await adding.getByRole('combobox').fill(dan.displayName);
  await adding.getByRole('option', { name: dan.displayName }).click();
  await adding.getByRole('button', { name: t.people('groupAddConfirm') }).click();
  await expect(adding).toBeHidden();
  await expect(list.getByText(dan.displayName)).toBeVisible();
  expect(await members()).toEqual([ada.userId, can.userId, dan.userId].sort());
  await expect(chatList(dan.page, t).getByRole('link', { name: 'Sevkiyat grubu' })).toBeVisible();

  // Can leaves from the row's menu, after confirming: the group goes from his list.
  await can.page
    .getByRole('button', { name: t.sidebar('options', { name: 'Sevkiyat grubu' }) })
    .click();
  await can.page.getByRole('menuitem', { name: t.sidebar('groupDetails') }).click();
  const hisDetails = can.page.getByRole('dialog', {
    name: t.people('groupTitle', { name: 'Sevkiyat grubu' }),
  });
  await hisDetails.getByRole('button', { name: t.people('groupLeave') }).click();
  const confirm = can.page.getByRole('dialog', {
    name: t.people('groupLeaveTitle', { name: 'Sevkiyat grubu' }),
  });
  await expect(confirm.getByText(t.people('groupLeaveBody'))).toBeVisible();
  await confirm.getByRole('button', { name: t.people('groupLeave') }).click();
  await expect(hisDetails).toBeHidden();
  await expect(chatList(can.page, t).getByRole('link', { name: 'Sevkiyat grubu' })).toHaveCount(0);
  await expect.poll(members).toEqual([ada.userId, dan.userId].sort());

  // Ada's open details read one member fewer when opened again; she can still write.
  await ada.page.keyboard.press('Escape');
  await expect(details).toBeHidden();
  await ada.page.getByRole('button', { name: t.timeline('groupDetails') }).click();
  await expect(details.getByText(t.people('groupMemberCount', { count: 2 }))).toBeVisible();
  await expect(details.getByText(can.displayName)).toHaveCount(0);
  await ada.page.keyboard.press('Escape');
  await expect(details).toBeHidden();
  await expect(composer(ada.page, t)).toBeEnabled();
});
