// Flow D3 (flows.md, m5-e2e-calls): a group call. Ada rings the group; Can answers; Dan declines
// the ring and joins later from the conversation's band (the check before joining, then "join").
// Each decodes the others' video; the three windows count the same length. The call goes on while
// anyone is in it and ends when the last one leaves; its card and length are in the three
// timelines, and the card read from history after a reload reads as the live one did.
import { randomUUID } from 'node:crypto';
import { durationText } from '../../src/text/callLine.ts';
import { expect, test } from './fixtures.ts';
import type { Person } from './fixtures.ts';
import { openConversation, send, serverHistory, textsOf } from './chat.ts';
import { mediaSkipReason } from '../rig/media.ts';
import {
  band,
  callWindow,
  cameraOn,
  cardLine,
  decodes,
  MEDIA_WAIT,
  PEOPLE_CALLS_REAL,
  ringBox,
  seatOf,
  serverCall,
  shownLength,
  startCall,
} from './calls-real.ts';

const skip = mediaSkipReason();
test.skip(skip !== null, skip ?? '');

const GROUP = 'Vardiya ekibi';

test('a group call: rung, answered, joined later from the band, ended by the last one out', async ({
  person,
}) => {
  test.setTimeout(240_000);
  const [ada, can, dan] = await Promise.all(
    PEOPLE_CALLS_REAL.group.map((ordinal) => person(ordinal, { node: 'media' })),
  );
  if (ada === undefined || can === undefined || dan === undefined) throw new Error('three people');
  const t = textsOf(ada);
  const created = await ada.api.post<{ conversation: { id: string } }>(
    '/api/v1/conversations/group',
    { requestId: randomUUID(), memberUserIds: [can.userId, dan.userId], title: GROUP },
  );
  const groupId = created.conversation.id;
  for (const someone of [ada, can, dan]) await openConversation(someone.page, t, groupId);
  await send(ada.page, t, 'Vardiya değişimi için kısa bir arama.');

  // Ada rings the group: both ring; Can answers, Dan declines.
  const callId = await startCall(ada.page, t, groupId);
  const canRing = ringBox(can.page, ada.displayName);
  const danRing = ringBox(dan.page, ada.displayName);
  await expect(canRing).toBeVisible({ timeout: MEDIA_WAIT });
  await expect(danRing).toBeVisible({ timeout: MEDIA_WAIT });
  await expect(canRing).toContainText(GROUP);
  await canRing.getByRole('button', { name: t.callKit('answer'), exact: true }).click();
  await danRing.getByRole('button', { name: t.callKit('decline'), exact: true }).click();
  await expect(danRing).toBeHidden({ timeout: MEDIA_WAIT });

  const windows = new Map<Person, ReturnType<typeof callWindow>>(
    [ada, can, dan].map((someone) => [someone, callWindow(someone.page, t, GROUP)]),
  );
  const windowOf = (someone: Person) => {
    const window = windows.get(someone);
    if (window === undefined) throw new Error('no window');
    return window;
  };
  for (const someone of [ada, can]) {
    await expect(windowOf(someone)).toBeVisible({ timeout: MEDIA_WAIT });
    await cameraOn(windowOf(someone), t);
  }
  await decodes(ada, can);
  await decodes(can, ada);

  // Dan's band says a call is going on in the conversation and offers to join it.
  const danBand = band(dan.page);
  await expect(danBand).toContainText(t.calls('bandCall'), { timeout: MEDIA_WAIT });
  await danBand.getByRole('button', { name: t.calls('joinCall'), exact: true }).click();
  // Joining from the band shows the check first (P40 c); then he joins and turns his camera on.
  const danWindow = windowOf(dan);
  await expect(danWindow).toBeVisible({ timeout: MEDIA_WAIT });
  await danWindow.locator('[data-call-join]').click();
  await expect(danWindow).toHaveAttribute('data-call-window', 'call', { timeout: MEDIA_WAIT });
  await cameraOn(danWindow, t);
  await decodes(dan, ada);
  await decodes(dan, can);
  await decodes(ada, dan);
  await decodes(can, dan);
  // The band now says he is in it, here.
  await expect(danBand).toContainText(t.calls('bandHere'), { timeout: MEDIA_WAIT });

  // The three windows count the same length (the server's start, not each device's).
  await expect
    .poll(
      async () => {
        const lengths = await Promise.all([ada, can, dan].map((p) => shownLength(windowOf(p))));
        if (lengths.some((length) => length === null)) return Number.POSITIVE_INFINITY;
        const known = lengths as number[];
        return Math.max(...known) - Math.min(...known);
      },
      { timeout: MEDIA_WAIT, message: 'the three windows show the same length' },
    )
    .toBeLessThanOrEqual(1);

  // Ada and then Can leave: the call goes on while anyone is in it.
  for (const leaving of [ada, can]) {
    await windowOf(leaving)
      .getByRole('button', { name: t.callKit('leave'), exact: true })
      .click();
    await expect(windowOf(leaving)).toBeHidden({ timeout: MEDIA_WAIT });
    await expect
      .poll(async () => seatOf((await serverCall(ada, callId)).call, leaving.userId), {
        timeout: MEDIA_WAIT,
      })
      .toBe('CALL_PARTICIPANT_STATE_LEFT');
    expect((await serverCall(ada, callId)).call.state).toBe('CALL_STATE_ACTIVE');
  }
  // Dan leaves last: it ends, completed.
  await danWindow.getByRole('button', { name: t.callKit('leave'), exact: true }).click();
  await expect(danWindow).toBeHidden({ timeout: MEDIA_WAIT });
  await expect
    .poll(async () => (await serverCall(ada, callId)).call.outcome, { timeout: MEDIA_WAIT })
    .toBe('CALL_OUTCOME_COMPLETED');

  // The card in the three timelines carries the length the server wrote. The server writes it after the end's commit,
  // its hints and the media server's calls (CallTransitions: a few seconds at most), or, when that trigger failed, at
  // the next reconciliation pass (within 30 s + 10 s): waited for, not read once.
  type Card = { call?: { callId: string; durationSeconds?: number } } | undefined;
  let card = undefined as Card;
  await expect
    .poll(
      async () => {
        card = (await serverHistory(ada.api, groupId)).at(-1) as Card;
        return card?.call?.callId;
      },
      { timeout: MEDIA_WAIT, message: "the call's card is the conversation's last message" },
    )
    .toBe(callId);
  const lasted = card?.call?.durationSeconds ?? 0;
  expect(lasted).toBeGreaterThan(0);
  const line = t.text('callLine', { what: t.text('callCall'), how: durationText('tr', lasted) });
  for (const someone of [ada, can, dan])
    await expect(cardLine(someone.page, callId)).toHaveText(line, { timeout: MEDIA_WAIT });
  // Read from history (a reload draws it from the device's store and the server), it is the same.
  for (const someone of [ada, can, dan]) {
    await someone.page.reload();
    await expect(cardLine(someone.page, callId)).toHaveText(line, { timeout: MEDIA_WAIT });
  }
});
