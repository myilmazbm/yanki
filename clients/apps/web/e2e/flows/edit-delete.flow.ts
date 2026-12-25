// Flow B5 (flows.md): in a channel, the writer edits and deletes her own messages, the channel
// owner removes someone else's, and the organisation administrator removes one by the link a
// member copied from the message menu; everybody sees the same, the server and the audit log agree.
import { expect, test } from './fixtures.ts';
import {
  messageRows,
  openConversation,
  rowMenu,
  send,
  serverHistory,
  textsOf,
  timeline,
} from './chat.ts';
import { ADMIN, PEOPLE_M } from './people.ts';
import { channelByApi } from './teams.ts';

test('edit, delete, moderator removal, administrator removal by link', async ({
  pair,
  person,
  rig,
}) => {
  const [ada, can] = await pair(PEOPLE_M.edit);
  const admin = await person(ADMIN);
  const t = textsOf(ada);
  const channelId = await channelByApi(ada, [can], 'Batı Ekibi', 'planlama');
  await openConversation(ada.page, t, channelId);
  await openConversation(can.page, t, channelId);
  // One after the other, each seen on the other screen first (B5 is not about simultaneous writes).
  const writes = [
    [ada, can, 'Toplantı saat 9'],
    [ada, can, 'Bunu yanlış yazdım'],
    [can, ada, 'Konu dışı bir mesaj'],
    [can, ada, 'Yöneticiye gidecek mesaj'],
  ] as const;
  for (const [writer, reader, body] of writes) {
    await send(writer.page, t, body);
    await expect(messageRows(reader.page, t, body)).toBeVisible();
  }
  const before = await serverHistory(ada.api, channelId);
  const idOf = (body: string) => before.find((message) => message.body === body)?.id;

  // Ada edits her message (the menu, opened with the mouse): Can sees the new text, "edited".
  await rowMenu(ada.page, t, 'Toplantı saat 9', t.actions('edit'));
  const editor = ada.page.getByRole('textbox', { name: t.composerParts('editLabel') });
  await editor.fill('Toplantı saat 10');
  await editor.press('Enter');
  await expect(messageRows(can.page, t, 'Toplantı saat 10')).toContainText(t.timeline('edited'));
  // Ada's own row: one phrase for assistive technology (P20 (hc) 3).
  await expect(
    messageRows(ada.page, t, 'Toplantı saat 10').getByText(
      `${t.timeline('edited')}, ${t.timeline('sent')}`,
      { exact: true },
    ),
  ).toBeAttached();
  await expect(messageRows(can.page, t, 'Toplantı saat 9')).toHaveCount(0);

  // Ada deletes her other message after the confirmation.
  await rowMenu(ada.page, t, 'Bunu yanlış yazdım', t.actions('delete'));
  const deleting = ada.page.getByRole('dialog', { name: t.actions('deleteTitle') });
  await deleting.getByRole('button', { name: t.actions('confirmDelete') }).click();
  await expect(messageRows(can.page, t, 'Bunu yanlış yazdım')).toHaveCount(0);
  await expect(messageRows(can.page, t, t.timeline('deleted'))).toHaveCount(1);

  // Ada, the channel's owner, removes Can's message as a moderator.
  await rowMenu(ada.page, t, 'Konu dışı bir mesaj', t.actions('removeAsModerator'));
  const removing = ada.page.getByRole('dialog', { name: t.actions('removeTitle') });
  await removing.getByRole('button', { name: t.actions('confirmRemove') }).click();
  await expect(messageRows(can.page, t, 'Konu dışı bir mesaj')).toHaveCount(0);
  await expect(messageRows(can.page, t, t.timeline('deletedByModerator'))).toHaveCount(1);

  // Can copies the link of his last message; the administrator removes it by that link.
  await can.context.grantPermissions(['clipboard-read', 'clipboard-write'], {
    origin: rig.baseUrl,
  });
  await rowMenu(can.page, t, 'Yöneticiye gidecek mesaj', t.actions('copyLink'));
  const target = before.find((message) => message.body === 'Yöneticiye gidecek mesaj');
  const link = await can.page.evaluate(() => navigator.clipboard.readText());
  expect(link).toBe(
    `${rig.baseUrl}/chat/${channelId}?seq=${target?.seq ?? ''}&message=${target?.id ?? ''}`,
  );
  await admin.page.getByRole('link', { name: t.shell('navAdmin') }).click();
  await admin.page
    .getByRole('navigation', { name: t.admin('panelNav') })
    .getByRole('button', { name: t.admin('screen_moderation') })
    .click();
  await admin.page.getByRole('textbox', { name: t.admin('removeMessageHint') }).fill(link);
  await admin.page.getByRole('button', { name: t.admin('removeMessage') }).click();
  const confirm = admin.page.getByRole('dialog', { name: t.admin('removeMessageConfirmTitle') });
  await confirm.getByRole('button', { name: t.admin('removeMessage') }).click();
  await expect(confirm).toBeHidden();
  await expect(messageRows(ada.page, t, 'Yöneticiye gidecek mesaj')).toHaveCount(0);
  await expect(messageRows(ada.page, t, t.timeline('deletedByModerator'))).toHaveCount(2);

  // The server: one edited, one deleted, two removed by a moderator; the removals audited.
  const after = new Map((await serverHistory(ada.api, channelId)).map((m) => [m.id, m]));
  const state = (body: string) => {
    const message = after.get(idOf(body) ?? '');
    return [
      message?.body ?? null,
      message?.deletedAt !== undefined,
      message?.deletedByModerator === true,
    ];
  };
  expect(state('Toplantı saat 9')).toEqual(['Toplantı saat 10', false, false]);
  expect(state('Bunu yanlış yazdım')).toEqual([null, true, false]);
  expect(state('Konu dışı bir mesaj')).toEqual([null, true, true]);
  expect(state('Yöneticiye gidecek mesaj')).toEqual([null, true, true]);
  const audit = await admin.api.get<{ rows: { action: string }[] }>(
    '/api/v1/admin/audit-log?action=message.',
  );
  const actions = audit.rows.map((row) => row.action);
  expect(actions.filter((action) => action === 'message.moderator_delete')).toHaveLength(2);

  // An edit in progress (m5-fix-web-threads): new messages do not push the field away from the one
  // who types in it, and a row that leaves the drawn range gives the text back when it returns.
  await send(ada.page, t, 'Yarın depoya');
  await rowMenu(ada.page, t, 'Yarın depoya', t.actions('edit'));
  await editor.pressSequentially(' uğra');
  for (let index = 1; index <= 40; index += 1) await send(can.page, t, `ara ${String(index)}`);
  const down = ada.page.getByRole('button', { name: /yeni mesaj/ });
  await expect(down).toBeVisible();
  await expect(editor).toBeFocused();
  await expect(editor).toBeInViewport();
  await editor.pressSequentially('yalım');
  // The app's shortcuts work from the field, as from the writing field (P20 (ha) 3).
  await editor.press('Control+G');
  const jump = ada.page.getByRole('dialog', { name: t.jump('jumpTitle') });
  await expect(jump).toBeVisible();
  await ada.page.keyboard.press('Escape');
  await expect(jump).toBeHidden();
  await expect(editor).toBeFocused();
  await down.click();
  await expect(messageRows(ada.page, t, 'ara 40')).toBeInViewport();
  await expect(editor).toHaveCount(0);
  await timeline(ada.page, t).hover();
  await expect(async () => {
    await ada.page.mouse.wheel(0, -300);
    await expect(editor).toBeInViewport({ timeout: 200 });
  }).toPass();
  await expect(editor).toHaveValue('Yarın depoya uğrayalım');
  await editor.press('Enter');
  await expect
    .poll(async () => (await serverHistory(ada.api, channelId)).map((m) => m.body))
    .toContain('Yarın depoya uğrayalım');

  // A half-written edit comes back with its conversation: after another section, after a reload
  // (m5-fix-leftovers-web). It takes no focus then, and Escape ends it for good.
  await timeline(ada.page, t).hover();
  await send(ada.page, t, 'Cuma teslim');
  await rowMenu(ada.page, t, 'Cuma teslim', t.actions('edit'));
  await editor.pressSequentially(' var');
  await ada.page.getByRole('link', { name: t.shell('navActivity'), exact: true }).click();
  await expect(editor).toHaveCount(0);
  await ada.page.goBack();
  await expect(editor).toHaveValue('Cuma teslim var');
  await expect(editor).not.toBeFocused();
  await ada.page.reload();
  await expect(editor).toHaveValue('Cuma teslim var');
  await expect(editor).toBeInViewport();
  await editor.press('Escape');
  await expect(editor).toHaveCount(0);
  await ada.page.reload();
  await expect(messageRows(ada.page, t, 'Cuma teslim')).toBeVisible();
  await expect(editor).toHaveCount(0);

  // The delete question stays while new messages take its row away, and acts on that message.
  await rowMenu(ada.page, t, 'Cuma teslim', t.actions('delete'));
  await expect(deleting).toBeVisible();
  for (let index = 41; index <= 80; index += 1) await send(can.page, t, `ara ${String(index)}`);
  await expect.poll(() => ada.page.getByText('ara 80', { exact: true }).count()).toBeGreaterThan(0);
  expect(await ada.page.getByText('Cuma teslim', { exact: true }).count()).toBe(0);
  await expect(deleting).toBeVisible();
  await deleting.getByRole('button', { name: t.actions('confirmDelete') }).click();
  await expect(deleting).toBeHidden();
  await expect
    .poll(async () => (await serverHistory(ada.api, channelId)).map((m) => m.body))
    .not.toContain('Cuma teslim');
});
