// Flow D2 (flows.md, m5-e2e-calls): a call answered on another device of the same person. Can has
// two devices (two browser profiles with the same session's cookie); both ring. He answers on the
// second: the first stops ringing within a second of the answer (exit line 4 b) and says the call
// was answered on another device, and its conversation's band says he is in it elsewhere and
// offers to bring it here; the note leaves the header's buttons free. The call works on the second
// device: each side decodes the other's video.
import type { Request } from '@playwright/test';
import { expect, test } from './fixtures.ts';
import { openConversation, send, startDirectChat, textsOf } from './chat.ts';
import { mediaSkipReason } from '../rig/media.ts';
import {
  band,
  callNote,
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

test('a ring answered on another device stops on the first, which says where the call is', async ({
  person,
}) => {
  test.setTimeout(180_000);
  const [adaOrdinal, canOrdinal] = PEOPLE_CALLS_REAL.secondDevice;
  const ada = await person(adaOrdinal, { node: 'media' });
  const canDesk = await person(canOrdinal, { node: 'media' });
  const canLaptop = await person(canOrdinal, { node: 'media' });
  const t = textsOf(ada);
  const conversationId = await startDirectChat(ada.page, t, canDesk.displayName);
  await send(ada.page, t, 'Hangi cihazdasın?');
  await openConversation(canDesk.page, t, conversationId);
  await openConversation(canLaptop.page, t, conversationId);

  const callId = await startCall(ada.page, t, conversationId);
  const deskRing = ringBox(canDesk.page, ada.displayName);
  const laptopRing = ringBox(canLaptop.page, ada.displayName);
  await expect(deskRing).toBeVisible({ timeout: MEDIA_WAIT });
  await expect(laptopRing).toBeVisible({ timeout: MEDIA_WAIT });

  // Answered on the laptop: the desk's ring stops within a second of the answer. The clock starts
  // when the page sends the accept (exit line 4 b counts from the accept, not from its response).
  const isAccept = (request: Request): boolean =>
    request.method() === 'POST' &&
    new URL(request.url()).pathname === `/api/v1/calls/${callId}/accept`;
  let answeredAt: number | undefined;
  const markSent = (request: Request): void => {
    if (answeredAt === undefined && isAccept(request)) answeredAt = Date.now();
  };
  canLaptop.page.on('request', markSent);
  const accepted = canLaptop.page.waitForResponse((response) => isAccept(response.request()));
  await laptopRing.getByRole('button', { name: t.callKit('answer'), exact: true }).click();
  await expect.poll(() => answeredAt, { timeout: MEDIA_WAIT }).toBeDefined();
  canLaptop.page.off('request', markSent);
  const sentAt = answeredAt ?? 0;
  const left = sentAt + 1_000 - Date.now();
  expect(left, 'time left of the second when the flow looks').toBeGreaterThan(0);
  await expect(deskRing).toBeHidden({ timeout: left });
  const stoppedIn = Date.now() - sentAt;
  expect((await accepted).status()).toBeLessThan(300);
  test.info().annotations.push({
    type: 'other device stops',
    description: `${String(stoppedIn)} ms after the accept was sent`,
  });

  // The desk says where the call is: answered on another device; the band offers to bring it here.
  const answeredNote = callNote(canDesk.page, t, t.calls('answeredElsewhere'));
  await expect(answeredNote).toBeVisible();
  // While that note is shown nothing lies over the header's own "bring it here" (`trial`: found
  // under the pointer, not pressed; the bound is shorter than the note's eight seconds).
  await canDesk.page
    .locator('[data-call-band]')
    .locator('xpath=preceding-sibling::*[1]')
    .getByRole('button', { name: t.calls('joinHere'), exact: true })
    .click({ trial: true, timeout: 4_000 });
  expect(await answeredNote.isVisible(), 'the note is still shown').toBe(true);
  await expect(band(canDesk.page)).toContainText(t.calls('bandElsewhere'), {
    timeout: MEDIA_WAIT,
  });
  await expect(band(canDesk.page).getByRole('button', { name: t.calls('joinHere') })).toBeVisible();
  await expect(callWindow(canDesk.page, t, ada.displayName)).toHaveCount(0);

  // The call is on the laptop: video both ways; the server holds the seat once.
  const adaWindow = callWindow(ada.page, t, canDesk.displayName);
  const laptopWindow = callWindow(canLaptop.page, t, ada.displayName);
  for (const window of [adaWindow, laptopWindow]) {
    await expect(window).toBeVisible({ timeout: MEDIA_WAIT });
    await cameraOn(window, t);
  }
  await decodes(ada, canLaptop);
  await decodes(canLaptop, ada);
  const held = (await serverCall(ada, callId)).call;
  expect(held.state).toBe('CALL_STATE_ACTIVE');
  expect(seatOf(held, canDesk.userId)).toBe('CALL_PARTICIPANT_STATE_JOINED');

  // Ada hangs up: the laptop sees the end; the desk's band goes.
  await adaWindow.getByRole('button', { name: t.callKit('leave'), exact: true }).click();
  await expect(callNote(canLaptop.page, t, t.calls('outEnded'))).toBeVisible({
    timeout: MEDIA_WAIT,
  });
  await expect(band(canDesk.page)).not.toContainText(t.calls('bandElsewhere'), {
    timeout: MEDIA_WAIT,
  });
  expect((await serverCall(ada, callId)).call.outcome).toBe('CALL_OUTCOME_COMPLETED');
});
