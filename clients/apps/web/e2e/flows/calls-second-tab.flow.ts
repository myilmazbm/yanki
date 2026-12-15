// Flow D5 (flows.md, m5-e2e-calls): a second tab while the first is in a call (T13, K5, P43 c).
// Can is in a call in his first tab; his second tab of the same browser profile says the app is
// open in another tab. "Use here" asks first, because the other tab is in a call: "stay" leaves
// everything as it was. A meeting's link opened in that second tab is not taken in: the tab says,
// in one sentence, that a link waits to be opened, and nothing is joined. All along the call in
// the first tab goes on: Can's page keeps decoding Ada's video and the server keeps his seat.
import { randomUUID } from 'node:crypto';
import { createTranslator } from '@yanki/i18n';
import { callQuestionMessages } from '../../src/data/takeover/messages.ts';
import { expect, test } from './fixtures.ts';
import { openConversation, send, startDirectChat, textsOf } from './chat.ts';
import { mediaSkipReason } from '../rig/media.ts';
import { ADMIN } from './people.ts';
import { product } from './text.ts';
import {
  callWindow,
  cameraOn,
  decodes,
  MEDIA_WAIT,
  PEOPLE_CALLS_REAL,
  ringBox,
  seatOf,
  serverCall,
  startCall,
} from './calls-real.ts';

const skip = mediaSkipReason();
test.skip(skip !== null, skip ?? '');

test('a second tab during a call: the take-over question, and a meeting link that waits', async ({
  person,
  serverAs,
}) => {
  test.setTimeout(180_000);
  const [ada, can] = await Promise.all(
    PEOPLE_CALLS_REAL.secondTab.map((ordinal) => person(ordinal, { node: 'media' })),
  );
  if (ada === undefined || can === undefined) throw new Error('two people');
  const t = textsOf(ada);
  const question = createTranslator(callQuestionMessages, can.locale);
  const conversationId = await startDirectChat(ada.page, t, can.displayName);
  await send(ada.page, t, 'Kısa bir arama.');
  await openConversation(can.page, t, conversationId);

  const callId = await startCall(ada.page, t, conversationId);
  const ring = ringBox(can.page, ada.displayName);
  await expect(ring).toBeVisible({ timeout: MEDIA_WAIT });
  await ring.getByRole('button', { name: t.callKit('answer'), exact: true }).click();
  const adaWindow = callWindow(ada.page, t, can.displayName);
  const canWindow = callWindow(can.page, t, ada.displayName);
  for (const window of [adaWindow, canWindow]) {
    await expect(window).toBeVisible({ timeout: MEDIA_WAIT });
    await cameraOn(window, t);
  }
  await decodes(can, ada);

  // The second tab says the app is open in another tab.
  const second = await can.newTab(`/chat/${conversationId}`);
  const otherTab = second.getByRole('heading', { name: t.shell('otherTabTitle', product) });
  await expect(otherTab).toBeVisible();
  // "Use here" asks first; "stay" changes nothing.
  await second.getByRole('button', { name: t.shell('useHere') }).click();
  const asked = second.getByRole('dialog', { name: question('callElsewhereTitle') });
  await expect(asked).toBeVisible({ timeout: MEDIA_WAIT });
  await expect(asked).toContainText(question('callElsewhereBody', product));
  await expect(
    asked.getByRole('button', { name: question('callElsewhereTake'), exact: true }),
  ).toBeVisible();
  await asked.getByRole('button', { name: question('callElsewhereStay'), exact: true }).click();
  await expect(asked).toBeHidden();
  await expect(otherTab).toBeVisible();
  await expect(canWindow).toBeVisible();
  await decodes(can, ada);

  // A meeting's link opened in the second tab waits there, said in one sentence; nothing is joined.
  const meeting = await (
    await serverAs(ADMIN, 'media')
  ).post<{ call: { id: string; secret?: string } }>('/api/v1/meetings', {
    requestId: randomUUID(),
    title: 'Planlama',
  });
  const joinsFromSecond: string[] = [];
  second.on('request', (request) => {
    if (request.method() === 'POST' && new URL(request.url()).pathname.startsWith('/api/v1/calls/'))
      joinsFromSecond.push(new URL(request.url()).pathname);
  });
  await second.goto(`/meet/${meeting.call.id}#${meeting.call.secret ?? ''}`);
  await expect(otherTab).toBeVisible({ timeout: MEDIA_WAIT });
  await expect(second.getByText(t.shell('meetingWaiting'), { exact: true })).toBeVisible();
  // The first tab's call goes on.
  await decodes(can, ada);
  await expect(canWindow).toBeVisible();
  const held = (await serverCall(ada, callId)).call;
  expect(held.state).toBe('CALL_STATE_ACTIVE');
  expect(seatOf(held, can.userId)).toBe('CALL_PARTICIPANT_STATE_JOINED');
  expect(joinsFromSecond).toEqual([]);
  await second.close();

  await adaWindow.getByRole('button', { name: t.callKit('leave'), exact: true }).click();
  await expect(canWindow).toBeHidden({ timeout: MEDIA_WAIT });
});
